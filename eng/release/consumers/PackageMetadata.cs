using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

var assembly = AssemblyName.GetAssemblyName(args[0]);
if (
    assembly.Name != Path.GetFileNameWithoutExtension(args[0])
    || !string.IsNullOrEmpty(assembly.CultureName)
    || assembly.GetPublicKeyToken() is { Length: > 0 }
)
    throw new InvalidOperationException(
        "Retain the library's name, neutral culture and unsigned identity."
    );

if (assembly.Version != new Version(1, 0, 0, 0))
    throw new InvalidOperationException(
        "Review persisted CLR identities before changing AssemblyVersion."
    );

var information = FileVersionInfo.GetVersionInfo(args[0]).ProductVersion ?? "";
if (FileVersionInfo.GetVersionInfo(args[0]).FileVersion != args[3].Split('-')[0] + ".0")
    throw new InvalidOperationException(
        "FileVersion must identify the selected release independently of CLR binding identity."
    );

if (
    !information.StartsWith(args[3] + "+", StringComparison.Ordinal)
    || !information.Contains(args[2], StringComparison.Ordinal)
)
    throw new InvalidOperationException(
        "InformationalVersion must identify package version and source revision."
    );

using var symbols = File.OpenRead(args[1]);
using var provider = MetadataReaderProvider.FromPortablePdbStream(symbols);
var reader = provider.GetMetadataReader();
var sourceLinkId = new Guid("CC110556-A091-4D38-9FEC-25AB9A351A6A");
var sourceLink = reader
    .CustomDebugInformation.Select(reader.GetCustomDebugInformation)
    .Single(item => reader.GetGuid(item.Kind) == sourceLinkId);
using var mapping = JsonDocument.Parse(reader.GetBlobBytes(sourceLink.Value));
var documents = mapping.RootElement.GetProperty("documents").EnumerateObject().ToArray();
if (
    documents.Length == 0
    || documents.Any(item =>
        !item
            .Value.GetString()!
            .StartsWith(
                $"https://raw.githubusercontent.com/oxface/gloaming/{args[2]}/",
                StringComparison.Ordinal
            )
    )
)
    throw new InvalidOperationException(
        "Source Link must use the canonical repository and exact revision."
    );

using var binary = File.OpenRead(args[0]);
using var pe = new PEReader(binary);
var codeView = pe.ReadDebugDirectory()
    .Single(item => item.Type == DebugDirectoryEntryType.CodeView);
var identity =
    reader.DebugMetadataHeader
    ?? throw new InvalidOperationException("Missing portable PDB identity.");
if (pe.ReadCodeViewDebugDirectoryData(codeView).Guid != new Guid(identity.Id.AsSpan()[..16]))
    throw new InvalidOperationException("Symbols must match the packaged assembly.");

Console.WriteLine(
    $"PASS metadata: {assembly.FullName}; {information}; canonical Source Link and matching symbols"
);
