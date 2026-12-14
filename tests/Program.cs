using System.Text;
using System.Xml;
using System.Xml.Linq;
using AizenX.Forge.Metadata;
using static System.Buffers.Binary.BinaryPrimitives;

int passed = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new Exception(label);
    Console.WriteLine($"ok  {label}");
    passed++;
}

void Reject<T>(Action action, string label) where T : Exception
{
    try { action(); }
    catch (T) { Check(true, label); return; }
    throw new Exception($"Expected {typeof(T).Name} for {label}");
}

static XDocument Export(byte[] data)
{
    using var output = new MemoryStream();
    NativeMetadataXml.Export(new MemoryStream(data), output);
    output.Position = 0;
    return XDocument.Load(output, LoadOptions.PreserveWhitespace);
}

static byte[] Compile(string xml)
{
    using var output = new MemoryStream();
    NativeMetadataXml.Compile(new MemoryStream(Encoding.UTF8.GetBytes(xml)), output);
    return output.ToArray();
}

static byte[] MakePso()
{
    // One big-endian U32 in one 4-byte block. All addresses are synthetic.
    var data = new byte[88];
    void Set(int offset, uint value) => WriteUInt32BigEndian(data.AsSpan(offset), value);
    "PSIN"u8.CopyTo(data);
    Set(4, 12);
    Set(8, 45);
    "PMAP"u8.CopyTo(data.AsSpan(12));
    Set(16, 32);
    Set(20, 1);
    WriteUInt16BigEndian(data.AsSpan(24), 1);
    Set(28, 42);
    Set(32, 8);
    Set(40, 4);
    "PSCH"u8.CopyTo(data.AsSpan(44));
    Set(48, 44);
    Set(52, 1);
    Set(56, 42);
    Set(60, 20);
    Set(64, 1);
    Set(68, 4);
    Set(76, 99);
    data[80] = 6;
    return data;
}

static byte[] MakePrd()
{
    // One little-endian U32, with a schema, member table and data block.
    var data = new byte[16 + 192];
    void Set(int offset, uint value) => WriteUInt32LittleEndian(data.AsSpan(16 + offset), value);
    "RSC8"u8.CopyTo(data);
    WriteUInt32LittleEndian(data.AsSpan(4), 31u << 8);
    WriteUInt32LittleEndian(data.AsSpan(8), 192);
    "0DRP"u8.CopyTo(data.AsSpan(32));
    Set(0x14, 'y');
    Set(0x20, 1);
    Set(0x28, 0x50000070);
    Set(0x38, 0x50000090);
    Set(0x48, 1);
    Set(0x4c, 1);
    Set(0x70, 42);
    Set(0x80, 0x500000a0);
    Set(0x88, 4);
    Set(0x8c, 1 << 16);
    Set(0x90, 42);
    Set(0x94, 4);
    Set(0x98, 0x500000b0);
    Set(0xa0, 99);
    Set(0xa8, 0x15);
    Set(0xb0, 45);
    return data;
}

const string sample = """
    <Rbf>
      <Node id="0" name="Fixture" first="17" second="29" attributes="1">
        <Value id="1" name="count" type="10">45</Value>
        <Value id="2" name="record" type="60" xml:space="preserve">  </Value>
        <Node id="3" name="child">
          <Value id="4" name="active" type="bool">true</Value>
          <Value id="2" name="record" type="60">A &amp; B</Value>
        </Node>
        <Bytes>wA==</Bytes>
      </Node>
      <Trailing>AA==</Trailing>
    </Rbf>
    """;
byte[] rbf = Compile(sample);
var tree = Export(rbf);
Check(Compile(tree.ToString()).SequenceEqual(rbf), "RBF structure, whitespace and padding");
tree.Descendants("Value").First().Value = "51";
Check(Export(Compile(tree.ToString())).Descendants("Value").First().Value == "51", "RBF edit");
Reject<InvalidDataException>(() => Compile("<Rbf/>"), "missing RBF node");
Reject<XmlException>(() => Compile("<!DOCTYPE Rbf><Rbf/>"), "DTD rejected");
Reject<NotSupportedException>(() => Export([0, 1, 2]), "unknown format");
foreach (var (format, bytes) in new[] { ("PSO", MakePso()), ("PRD0", MakePrd()) })
{
    var xml = Export(bytes);
    var field = xml.Descendants("Field").Single();
    Check(field.Value == "45" && (string?)xml.Root?.Attribute("format") == format, $"{format} scalar");
    Check(Compile(xml.ToString()).SequenceEqual(bytes), $"{format} byte round trip");
    field.Value = "65537";
    var updated = Compile(xml.ToString());
    Check(Export(updated).Descendants("Field").Single().Value == "65537", $"{format} edit");
    field.AddAfterSelf(new XElement(field));
    Reject<InvalidDataException>(() => Compile(xml.ToString()), $"{format} duplicate field");
    field.Remove();
    xml.Descendants("Field").Single().SetAttributeValue("offset", 1);
    Reject<InvalidDataException>(() => Compile(xml.ToString()), $"{format} offset outside schema");
    Reject<InvalidDataException>(() => Export(bytes[..^1]), $"{format} truncated input");
}
var invalid = MakePrd();
invalid[5] = 0;
Reject<InvalidDataException>(() => Export(invalid), "non-clear resource");
Console.WriteLine($"{passed} checks passed");
