using AizenX.Forge.Metadata;
using System.Xml;

if (args is ["--help"] or ["-h"] || args.Length != 3 || args[0] is not ("export" or "compile"))
{
    Console.WriteLine("Usage: forge-metadata <export|compile> INPUT OUTPUT");
    return args is ["--help"] or ["-h"] ? 0 : 2;
}

try
{
    using var input = File.OpenRead(args[1]);
    using var result = new MemoryStream();
    if (args[0] == "export")
        NativeMetadataXml.Export(input, result);
    else
        NativeMetadataXml.Compile(input, result);

    using var output = new FileStream(args[2], FileMode.CreateNew, FileAccess.Write);
    result.WriteTo(output);
    return 0;
}
catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
    or XmlException or FormatException or OverflowException or NotSupportedException or ArgumentException)
{
    Console.Error.WriteLine($"forge-metadata: {error.Message}");
    return 1;
}
