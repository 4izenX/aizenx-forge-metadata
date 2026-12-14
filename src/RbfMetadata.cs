using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace AizenX.Forge.Metadata;

internal static class RbfMetadata
{
    internal static XDocument Export(byte[] bytes)
    {
        using var file = new MemoryStream(bytes, writable: false);
        using var reader = new BinaryReader(file, Encoding.Latin1);
        if (reader.ReadUInt32() != 0x30464252)
            throw new InvalidDataException("Missing RBF0 magic.");
        var names = new List<string>();
        XElement node = ReadNode(reader, names, 0);
        byte[] padding = reader.ReadBytes(checked((int)(file.Length - file.Position)));
        return new XDocument(new XElement("Rbf", node, new XElement("Trailing", Convert.ToBase64String(padding))));
    }

    private static XElement ReadNode(BinaryReader input, List<string> names, int depth)
    {
        if (depth >= 128)
            throw new InvalidDataException("RBF nesting exceeds 128 nodes.");
        byte tag = input.ReadByte();
        byte kind = input.ReadByte();
        if (tag >= 0xfd || kind != 0)
            throw new InvalidDataException("RBF root is not a structure.");
        return ReadStructure(input, names, depth, Describe(input, names, tag, "Node"));
    }

    private static XElement ReadStructure(BinaryReader input, List<string> names, int depth, XElement node)
    {
        if (depth >= 128)
            throw new InvalidDataException("RBF nesting exceeds 128 nodes.");
        node.Add(new XAttribute("first", input.ReadInt16()), new XAttribute("second", input.ReadInt16()),
            new XAttribute("attributes", input.ReadInt16()));
        while (true)
        {
            byte tag = input.ReadByte();
            byte kind = input.ReadByte();
            if (tag == 0xff && kind == 0xff)
                return node;
            if (tag == 0xfd && kind == 0xff)
            {
                int length = checked((int)input.ReadUInt32());
                node.Add(new XElement("Bytes", Convert.ToBase64String(ReadExact(input, length))));
                continue;
            }
            if (tag >= 0xfd)
                throw new InvalidDataException("Invalid RBF record marker.");

            XElement value = Describe(input, names, tag, kind == 0 ? "Node" : "Value");
            if (kind == 0)
            {
                node.Add(ReadStructure(input, names, depth + 1, value));
                continue;
            }

            value.Add(new XAttribute("type", kind is 0x20 or 0x30 ? "bool" : $"{kind:X2}"));
            switch (kind)
            {
                case 0x10: value.Value = XmlConvert.ToString(input.ReadUInt32()); break;
                case 0x20: value.Value = "true"; break;
                case 0x30: value.Value = "false"; break;
                case 0x40: value.Value = $"{input.ReadUInt32():X8}"; break;
                case 0x50: value.Value = $"{input.ReadUInt32():X8} {input.ReadUInt32():X8} {input.ReadUInt32():X8}"; break;
                case 0x60:
                    byte[] bytes = ReadExact(input, input.ReadUInt16());
                    string text = Encoding.Latin1.GetString(bytes);
                    if (text.All(XmlConvert.IsXmlChar) && !text.Contains('\r'))
                        value.Value = text;
                    else
                    {
                        value.Add(new XAttribute("encoding", "base64"));
                        value.Value = Convert.ToBase64String(bytes);
                    }
                    break;
                default: throw new NotSupportedException($"Unsupported RBF record 0x{kind:X2}.");
            }
            node.Add(value);
        }
    }

    private static XElement Describe(BinaryReader input, List<string> names, byte tag, string label)
    {
        if (tag > names.Count)
            throw new InvalidDataException("RBF descriptor was used before its definition.");
        bool first = tag == names.Count;
        if (first)
        {
            string name = Encoding.Latin1.GetString(ReadExact(input, input.ReadUInt16()));
            if (!name.All(XmlConvert.IsXmlChar) || name.Contains('\r'))
                throw new InvalidDataException("RBF descriptor contains invalid XML characters.");
            names.Add(name);
        }
        return new XElement(label, new XAttribute("id", tag), new XAttribute("name", names[tag]));
    }

    internal static byte[] Compile(XElement root)
    {
        using var file = new MemoryStream();
        using var writer = new BinaryWriter(file, Encoding.Latin1, leaveOpen: true);
        writer.Write(0x30464252u);
        XElement[] nodes = root.Elements("Node").ToArray();
        if (nodes.Length != 1)
            throw new InvalidDataException("RBF XML must contain one root node.");
        WriteNode(writer, nodes[0], [], 0);
        if (root.Element("Trailing") is { } trailing)
            writer.Write(Convert.FromBase64String(trailing.Value));
        byte[] result = file.ToArray();
        _ = Export(result);
        return result;
    }

    private static void WriteNode(BinaryWriter output, XElement node, List<string> names, int depth)
    {
        if (depth >= 128)
            throw new InvalidDataException("RBF nesting exceeds 128 nodes.");
        WriteDescriptor(output, node, names, 0);
        output.Write(checked((short)((int?)node.Attribute("first") ?? 0)));
        output.Write(checked((short)((int?)node.Attribute("second") ?? 0)));
        output.Write(checked((short)((int?)node.Attribute("attributes") ?? 0)));
        foreach (XElement child in node.Elements())
        {
            if (child.Name == "Node")
            {
                WriteNode(output, child, names, depth + 1);
                continue;
            }
            if (child.Name == "Bytes")
            {
                byte[] bytes = Convert.FromBase64String(child.Value);
                output.Write((ushort)0xfffd);
                output.Write((uint)bytes.Length);
                output.Write(bytes);
                continue;
            }
            if (child.Name != "Value")
                throw new InvalidDataException("Invalid RBF element.");
            string type = (string?)child.Attribute("type") ?? "";
            byte kind = type == "bool" ? (XmlConvert.ToBoolean(child.Value) ? (byte)0x20 : (byte)0x30)
                : Convert.ToByte(type, 16);
            WriteDescriptor(output, child, names, kind);
            switch (kind)
            {
                case 0x10: output.Write(XmlConvert.ToUInt32(child.Value)); break;
                case 0x20 or 0x30: break;
                case 0x40: output.Write(Convert.ToUInt32(child.Value, 16)); break;
                case 0x50:
                    string[] components = child.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (components.Length != 3)
                        throw new InvalidDataException("RBF vector must contain three hexadecimal float words.");
                    foreach (string component in components)
                        output.Write(Convert.ToUInt32(component, 16));
                    break;
                case 0x60:
                    byte[] text = (string?)child.Attribute("encoding") == "base64"
                        ? Convert.FromBase64String(child.Value) : ToLatin1(child.Value);
                    output.Write(checked((ushort)text.Length));
                    output.Write(text);
                    break;
                default: throw new NotSupportedException($"Unsupported RBF value type {type}.");
            }
        }
        output.Write(ushort.MaxValue);
    }

    private static void WriteDescriptor(BinaryWriter output, XElement element, List<string> names, byte kind)
    {
        int id = (int?)element.Attribute("id") ?? -1;
        string name = (string?)element.Attribute("name") ?? "";
        if (id < 0 || id >= 0xfd || id > names.Count)
            throw new InvalidDataException("RBF descriptor index is out of sequence.");
        output.Write((byte)id);
        output.Write(kind);
        if (id == names.Count)
        {
            byte[] encoded = ToLatin1(name);
            output.Write(checked((ushort)encoded.Length));
            output.Write(encoded);
            names.Add(name);
        }
        else if (name != names[id])
            throw new InvalidDataException("RBF descriptor references must use a consistent name.");
    }

    private static byte[] ToLatin1(string text)
    {
        if (text.Any(character => character > byte.MaxValue))
            throw new InvalidDataException("RBF text must fit the one-byte character encoding.");
        return Encoding.Latin1.GetBytes(text);
    }

    private static byte[] ReadExact(BinaryReader reader, int length)
    {
        if (length < 0 || length > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("RBF payload is truncated.");
        return reader.ReadBytes(length);
    }
}
