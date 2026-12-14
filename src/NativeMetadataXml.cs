using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace AizenX.Forge.Metadata;

internal static class NativeMetadataXml
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private const int MaxFields = 200_000;
    internal static void Export(Stream input, Stream output)
    {
        if (input.Length > MaxBytes)
            throw new InvalidDataException("Metadata is larger than 64 MiB.");
        byte[] file = new byte[checked((int)input.Length)];
        input.ReadExactly(file);
        if (file.AsSpan().StartsWith("RBF0"u8))
        {
            RbfMetadata.Export(file).Save(output);
            return;
        }

        Layout layout = Parse(file);
        var root = new XElement("ForgeMetadata", new XAttribute("format", layout.Format),
            new XAttribute("rootBlock", layout.RootBlock),
            new XElement("Template", Convert.ToBase64String(file)),
            new XElement("Fields", layout.Sites.Select(site => new XElement("Field",
                new XAttribute("offset", site.Offset),
                new XAttribute("name", site.Name.ToString("X8", CultureInfo.InvariantCulture)),
                new XAttribute("block", site.Block),
                new XAttribute("component", site.Component),
                new XAttribute("type", site.Kind),
                site.Read(file)))));
        new XDocument(root).Save(output);
    }

    internal static void Compile(Stream input, Stream output)
    {
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxBytes * 3L
        });
        XElement root = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root ??
            throw new InvalidDataException("Metadata XML has no root element.");
        if (root.Name == "Rbf")
        {
            output.Write(RbfMetadata.Compile(root));
            return;
        }

        if (root.Name != "ForgeMetadata")
            throw new InvalidDataException("Unsupported metadata XML.");
        byte[] file = Convert.FromBase64String(root.Element("Template")?.Value ??
            throw new InvalidDataException("Metadata XML has no binary template."));
        if (file.Length > MaxBytes)
            throw new InvalidDataException("Metadata template is larger than 64 MiB.");

        Layout layout = Parse(file);
        if ((string?)root.Attribute("format") != layout.Format)
            throw new InvalidDataException("XML format and binary template disagree.");

        var sites = layout.Sites.ToDictionary(site => site.Offset);
        var applied = new HashSet<int>();
        bool changed = false;
        foreach (XElement field in root.Element("Fields")?.Elements("Field") ?? [])
        {
            int offset = (int?)field.Attribute("offset") ?? -1;
            if (!applied.Add(offset) || !sites.TryGetValue(offset, out Site? site) ||
                (string?)field.Attribute("type") != site.Kind.ToString())
                throw new InvalidDataException("XML refers to a field outside the schema or repeats a field.");
            if (field.Value == site.Read(file))
                continue;
            site.Write(file, field.Value);
            changed = true;
        }

        if (changed && layout.Checksum is { } checksum)
            checksum.Recalculate(file);
        _ = Parse(file);
        output.Write(file);
    }

    private static Layout Parse(byte[] file)
    {
        if (file.AsSpan().StartsWith("PSIN"u8))
            return ParsePso(file);
        if (file.AsSpan().StartsWith("RSC8"u8))
            return ParsePrd(file);
        throw new NotSupportedException("Metadata is neither PSO, RBF0 nor an RSC8 PRD0 resource.");
    }

    private static Layout ParsePso(byte[] file)
    {
        ReadOnlySpan<byte> bytes = file;
        var sections = new Dictionary<string, (int Offset, int Length)>();
        for (int at = 0; at < bytes.Length;)
        {
            Need(bytes, at, 8);
            string name = Encoding.ASCII.GetString(bytes.Slice(at, 4));
            int length = checked((int)Be32(bytes, at + 4));
            if (length < 8 || !sections.TryAdd(name, (at, length)))
                throw new InvalidDataException("Invalid or repeated PSO section.");
            Need(bytes, at, length);
            at += length;
        }

        if (!sections.TryGetValue("PSIN", out var data) ||
            !sections.TryGetValue("PMAP", out var blockTable) ||
            !sections.TryGetValue("PSCH", out var schema))
            throw new InvalidDataException("PSO lacks a data, block or schema section.");

        ReadOnlySpan<byte> map = bytes.Slice(blockTable.Offset, blockTable.Length);
        Need(map, 0, 16);
        int root = checked((int)Be32(map, 8));
        int count = Be16(map, 12);
        int offset = 16;
        if (count == 0 || (count & 0x8000) != 0)
        {
            Need(map, 0, 24);
            count = Be16(map, 16);
            offset = 24;
        }
        Need(map, offset, count * 16);
        var blocks = new Block[count];
        for (int i = 0; i < count; i++)
        {
            int field = offset + i * 16;
            int pointer = checked((int)Be32(map, field + 4));
            int length = checked((int)Be32(map, field + 12));
            Need(bytes[..data.Length], pointer, length);
            blocks[i] = new Block(Be32(map, field), pointer, length);
        }

        ReadOnlySpan<byte> definitions = bytes.Slice(schema.Offset, schema.Length);
        Need(definitions, 0, 12);
        int types = checked((int)Be32(definitions, 8));
        Need(definitions, 12, checked(types * 8));
        int memberBudget = MaxFields;
        var structures = new Dictionary<uint, Structure>();
        for (int i = 0; i < types; i++)
        {
            uint name = Be32(definitions, 12 + i * 8);
            int address = checked((int)Be32(definitions, 16 + i * 8));
            Need(definitions, address, 4);
            uint info = Be32(definitions, address);
            if (info >> 24 != 0)
                continue;
            Need(definitions, address, 12);
            int size = checked((int)Be32(definitions, address + 4));
            int members = (ushort)info;
            if ((memberBudget -= members) < 0)
                throw new InvalidDataException("PSO schema is too large.");
            Need(definitions, address + 12, members * 12);
            var fields = new Member[members];
            for (int j = 0; j < members; j++)
            {
                int at = address + 12 + j * 12;
                fields[j] = new Member(Be32(definitions, at), Be16(definitions, at + 6),
                    MapPsoType(definitions[at + 4], definitions[at + 5]));
            }
            structures.TryAdd(name, new Structure(size, fields));
        }

        Checksum? checksum = null;
        if (sections.TryGetValue("CHKS", out var check))
        {
            if (check.Length is not (16 or 20) || Be32(bytes, check.Offset + 8) != bytes.Length)
                throw new InvalidDataException("Unsupported PSO checksum section.");
            checksum = new Checksum(check.Offset, check.Length == 20 ? 0x3fac_7125u : 0);
            if (checksum.Compute(file) != Be32(bytes, check.Offset + 12))
                throw new InvalidDataException("The PSO checksum does not match.");
        }

        return Describe("PSO", root, blocks, structures, true, checksum);
    }

    private static Layout ParsePrd(byte[] file)
    {
        // Only already-decoded pages are accepted. Validate sizes before following pointers.
        const int start = 16;
        Need(file, 0, start);
        uint flags = Le32(file, 4);
        uint first = Le32(file, 8), second = Le32(file, 12);
        int sizeVirtual = checked((int)(first & 0xffff_fff0u));
        long sizePhysical = second & 0xffff_fff0u;
        uint version = ((first & 15) << 4) | (second & 15);
        if (flags != ((31u << 8) | version) || sizeVirtual < 0x70 ||
            file.Length != start + (long)sizeVirtual + sizePhysical)
            throw new InvalidDataException("PRD0 requires clear RSC8 pages and matching flags.");
        ReadOnlySpan<byte> virtualPage = file.AsSpan(start, sizeVirtual);
        if (!virtualPage.Slice(0x10, 4).SequenceEqual("0DRP"u8) || Le32(virtualPage, 0x14) != 'y')
            throw new NotSupportedException("RSC8 payload is not PC PRD0 metadata.");

        int root = checked((int)Le64(virtualPage, 0x20));
        int typeCount = Le16(virtualPage, 0x48);
        int blockCount = Le16(virtualPage, 0x4c);
        int types = typeCount == 0 ? 0 : ResourcePointer(virtualPage, Le64(virtualPage, 0x28), typeCount * 32);
        int table = ResourcePointer(virtualPage, Le64(virtualPage, 0x38), blockCount * 16);
        var blocks = new Block[blockCount];
        for (int i = 0; i < blocks.Length; i++)
        {
            int at = table + i * 16;
            int size = checked((int)Le32(virtualPage, at + 4));
            ulong pointer = Le64(virtualPage, at + 8);
            int address = size == 0 ? 0 : ResourcePointer(virtualPage, pointer, size);
            blocks[i] = new Block(Le32(virtualPage, at), start + address, size);
        }

        int memberBudget = MaxFields;
        var schemas = new Dictionary<uint, Structure>();
        for (int i = 0; i < typeCount; i++)
        {
            int at = types + i * 32;
            int count = Le16(virtualPage, at + 30);
            if ((memberBudget -= count) < 0)
                throw new InvalidDataException("PRD0 schema is too large.");
            int memberTable = count == 0 ? 0 : ResourcePointer(virtualPage, Le64(virtualPage, at + 16), count * 16);
            var fields = new Member[count];
            for (int j = 0; j < count; j++)
            {
                int field = memberTable + j * 16;
                fields[j] = new Member(Le32(virtualPage, field), unchecked((int)Le32(virtualPage, field + 4)),
                    MapPrdType(virtualPage[field + 8]));
            }
            schemas.TryAdd(Le32(virtualPage, at), new Structure(checked((int)Le32(virtualPage, at + 24)), fields));
        }

        return Describe("PRD0", root, blocks, schemas, false, null);
    }

    private static Layout Describe(string format, int root, Block[] blocks, Dictionary<uint, Structure> structures,
        bool bigEndian, Checksum? checksum)
    {
        if (root < 1 || root > blocks.Length)
            throw new InvalidDataException("Metadata root block is out of range.");
        long visits = 0;
        var sites = new SortedDictionary<int, Site>();
        for (int i = 0; i < blocks.Length; i++)
        {
            Block block = blocks[i];
            if (!structures.TryGetValue(block.Type, out Structure? type) || type.Size <= 0 ||
                block.Length < type.Size || block.Length % type.Size != 0)
                continue;

            if (type.Members.Length == 0) continue;
            visits += (long)(block.Length / type.Size) * type.Members.Length;
            if (visits > 5_000_000) throw new InvalidDataException("Schema visit limit exceeded.");
            for (int local = 0; local <= block.Length - type.Size; local += type.Size)
            foreach (Member member in type.Members)
            {
                if (member.Name == 0x100 || member.Kind == Scalar.None || member.Offset < 0 ||
                    member.Offset > type.Size - Size(member.Kind))
                    continue;

                int components = member.Kind is Scalar.Vec2 or Scalar.Vec3 or Scalar.Vec4 ? Size(member.Kind) / 4 : 1;
                for (int component = 0; component < components; component++)
                {
                    int address = block.Offset + local + member.Offset + component * 4;
                    sites.TryAdd(address, new Site(address, i + 1, member.Name,
                        components == 1 ? member.Kind : Scalar.Float, component, bigEndian));
                }
                if (sites.Count > MaxFields)
                    throw new InvalidDataException("Metadata has more than 200,000 editable scalar fields.");
            }
        }

        return new Layout(format, root, sites.Values.ToArray(), checksum);
    }

    private static Scalar MapPsoType(int type, int subtype) => type switch
    {
        0 => Scalar.Bool, 1 => Scalar.I8, 2 => Scalar.U8, 3 => Scalar.I16, 4 => Scalar.U16,
        5 => Scalar.I32, 6 => Scalar.U32, 7 => Scalar.Float, 8 => Scalar.Vec2, 9 or 0x14 => Scalar.Vec3,
        0x0a or 0x15 => Scalar.Vec4, 0x0b when subtype is 7 or 8 => Scalar.U32, 0x20 => Scalar.U64,
        _ => Scalar.None
    };

    private static Scalar MapPrdType(int type) => type switch
    {
        1 => Scalar.Bool, 0x10 => Scalar.I8, 0x11 or 0x60 => Scalar.U8, 0x12 => Scalar.I16,
        0x13 or 0x64 => Scalar.U16, 0x14 => Scalar.I32, 0x15 or 0x4a or 0x62 or 0x63 or 0x65 => Scalar.U32,
        0x21 => Scalar.Float, 0x33 => Scalar.Vec3, 0x34 => Scalar.Vec4, _ => Scalar.None
    };

    private static int ResourcePointer(ReadOnlySpan<byte> page, ulong pointer, int length)
    {
        int offset = (int)(pointer & 0x0fff_ffff);
        if (pointer >> 28 != 5)
            throw new InvalidDataException("Metadata pointer does not address the virtual resource page.");
        Need(page, offset, length);
        return offset;
    }

    private static void Need(ReadOnlySpan<byte> data, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > data.Length || length > data.Length - offset)
            throw new InvalidDataException("Metadata offset or length is outside its container.");
    }

    private static ushort Be16(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16BigEndian(b[at..]);
    private static uint Be32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32BigEndian(b[at..]);
    private static ushort Le16(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b[at..]);
    private static uint Le32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
    private static ulong Le64(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt64LittleEndian(b[at..]);
    private static int Size(Scalar kind) => kind switch
    {
        Scalar.Bool or Scalar.I8 or Scalar.U8 => 1, Scalar.I16 or Scalar.U16 => 2,
        Scalar.I32 or Scalar.U32 or Scalar.Float => 4, Scalar.U64 or Scalar.Vec2 => 8,
        Scalar.Vec3 => 12, Scalar.Vec4 => 16, _ => 0
    };

    private enum Scalar { None, Bool, I8, U8, I16, U16, I32, U32, U64, Float, Vec2, Vec3, Vec4 }
    private sealed record Block(uint Type, int Offset, int Length);
    private sealed record Member(uint Name, int Offset, Scalar Kind);
    private sealed record Structure(int Size, Member[] Members);
    private sealed record Layout(string Format, int RootBlock, Site[] Sites, Checksum? Checksum);

    private sealed record Site(int Offset, int Block, uint Name, Scalar Kind, int Component, bool Big)
    {
        internal string Read(ReadOnlySpan<byte> file)
        {
            ReadOnlySpan<byte> bytes = file[Offset..];
            ulong value = Size(Kind) switch
            {
                1 => bytes[0], 2 => Big ? Be16(bytes, 0) : Le16(bytes, 0),
                4 => Big ? Be32(bytes, 0) : Le32(bytes, 0),
                8 => Big ? BinaryPrimitives.ReadUInt64BigEndian(bytes) : Le64(bytes, 0),
                _ => 0
            };
            return Kind switch
            {
                Scalar.Bool => value == 0 ? "false" : "true",
                Scalar.I8 => ((sbyte)value).ToString(CultureInfo.InvariantCulture),
                Scalar.I16 => ((short)value).ToString(CultureInfo.InvariantCulture),
                Scalar.I32 => ((int)value).ToString(CultureInfo.InvariantCulture),
                Scalar.Float => XmlConvert.ToString(BitConverter.UInt32BitsToSingle((uint)value)),
                _ => value.ToString(CultureInfo.InvariantCulture)
            };
        }

        internal void Write(Span<byte> file, string text)
        {
            ulong value = Kind switch
            {
                Scalar.Bool => XmlConvert.ToBoolean(text) ? 1UL : 0UL,
                Scalar.I8 => unchecked((byte)XmlConvert.ToSByte(text)), Scalar.U8 => XmlConvert.ToByte(text),
                Scalar.I16 => unchecked((ushort)XmlConvert.ToInt16(text)), Scalar.U16 => XmlConvert.ToUInt16(text),
                Scalar.I32 => unchecked((uint)XmlConvert.ToInt32(text)), Scalar.U32 => XmlConvert.ToUInt32(text),
                Scalar.U64 => XmlConvert.ToUInt64(text), Scalar.Float => BitConverter.SingleToUInt32Bits(XmlConvert.ToSingle(text)),
                _ => throw new InvalidDataException("Unsupported metadata scalar.")
            };
            Span<byte> data = file.Slice(Offset, Size(Kind));
            for (int i = 0; i < data.Length; i++)
                data[Big ? data.Length - i - 1 : i] = (byte)(value >> (i * 8));
        }
    }

    private sealed record Checksum(int Offset, uint Seed)
    {
        internal uint Compute(byte[] data)
        {
            uint hash = Seed;
            for (int i = 0; i < data.Length; i++)
            {
                int value = i >= Offset + 8 && i < Offset + 16 ? 0 : (sbyte)data[i];
                hash = unchecked((uint)(hash + value));
                hash += hash << 10;
                hash ^= hash >> 6;
            }
            hash += hash << 3;
            hash ^= hash >> 11;
            return hash + (hash << 15);
        }

        internal void Recalculate(byte[] data) => BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(Offset + 12), Compute(data));
    }
}
