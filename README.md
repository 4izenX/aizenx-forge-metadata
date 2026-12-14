# AizenX Forge Metadata

[![Offline checks](https://github.com/4izenX/aizenx-forge-metadata/actions/workflows/ci.yml/badge.svg)](https://github.com/4izenX/aizenx-forge-metadata/actions/workflows/ci.yml) · [Releases](https://github.com/4izenX/aizenx-forge-metadata/releases) · [Issues](https://github.com/4izenX/aizenx-forge-metadata/issues) · [Contributing](CONTRIBUTING.md)

Convert loose binary metadata to editable XML and rebuild a new file with a small .NET CLI. Work on files you have permission to process. No game installation, GUI or external NuGet packages are required.

| Input | What you can edit | How the original layout survives |
| --- | --- | --- |
| RBF0 | Nested nodes, attributes, scalar values and byte records | XML stores descriptor IDs, opaque records and trailing bytes |
| PSO | Recognized scalar fields and vector components | The writer validates offsets and types against the embedded schema and updates supported checksums |
| PRD0 | Recognized fields on clear PC RSC8 pages | The reader bounds-checks virtual pointers and preserves the page layout |

## Build and run

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). From the repository root, build and run the CLI.

```sh
dotnet build src -c Release
dotnet run --project src -c Release --no-build -- --help
```

For a local install, run `dotnet publish src -c Release --self-contained false -o build/cli`. Run `dotnet build/cli/forge-metadata.dll --help` with the .NET 10 runtime.

### Try a round trip

Save this synthetic example as `counter.xml` in a scratch directory. Run the commands below from the repository root with paths adjusted to your scratch directory.

```xml
<Rbf>
  <Node id="0" name="Counter">
    <Value id="1" name="total" type="10">45</Value>
  </Node>
</Rbf>
```

```sh
dotnet run --project src -- compile counter.xml counter.rbf
dotnet run --project src -- export counter.rbf view.xml
```

Change `45` to `51` in `view.xml`, then rebuild and inspect the result.

```sh
dotnet run --project src -- compile view.xml edited.rbf
dotnet run --project src -- export edited.rbf check.xml
```

Every output must be a new file. Exit status 0 indicates success, 1 a conversion or I/O failure, and 2 a command syntax error.

## Architecture and limits

- [Program.cs](src/Program.cs) selects the conversion and creates the output only after conversion succeeds.
- [RbfMetadata.cs](src/RbfMetadata.cs) reads and writes the RBF0 record tree. Numeric type codes are hexadecimal. Descriptor IDs are assigned in first-use order.
- [NativeMetadataXml.cs](src/NativeMetadataXml.cs) walks big-endian PSO sections and little-endian PRD0 pages. Field names are hexadecimal IDs. Edit field values only. Unknown fields stay in the template.

**Keep exported XML private.** PSO and PRD0 XML embeds the full original file as base64. RBF XML can also contain original data. Never attach those exports to public issues.

Binary input is limited to 64 MiB. Packed pages and archive extraction are outside this tool's scope. No game resources ship here. Successful conversion alone cannot establish compatibility with a particular game build.

## Tests

```sh
dotnet run --project tests -c Release
```

The console suite builds its samples in memory. It checks byte-for-byte round trips, edits in both byte orders, invalid offsets, duplicate fields, unsupported pages, truncated buffers and XML document type rejection.

## Project

This standalone CLI has its own version history. The related [AizenX Forge desktop application on Nexus Mods](https://www.nexusmods.com/reddeadredemption2/mods/12004) is distributed separately.

[MIT](LICENSE) · 4izenX / AizenX Forge
