using System.Xml.Linq;

namespace Gloaming.ArchitectureTests;

internal sealed record ProjectDeclaration(string Name, string FilePath, XDocument Document)
{
    public static ProjectDeclaration Load(string path)
    {
        string fullPath = Path.GetFullPath(path);
        return new(Path.GetFileNameWithoutExtension(fullPath), fullPath, XDocument.Load(fullPath));
    }

    public string[] ProjectPaths =>
        Items("ProjectReference")
            .Select(include =>
                Path.GetFullPath(Path.Combine(Path.GetDirectoryName(FilePath)!, include))
            )
            .ToArray();

    public string[] Projects =>
        Items("ProjectReference")
            .Select(include => Path.GetFileNameWithoutExtension(include))
            .Order(StringComparer.Ordinal)
            .ToArray();

    public string[] Packages => Items("PackageReference").Order(StringComparer.Ordinal).ToArray();

    public string[] Frameworks =>
        Items("FrameworkReference").Order(StringComparer.Ordinal).ToArray();

    public string[] InternalsVisibleTo =>
        Items("InternalsVisibleTo").Order(StringComparer.Ordinal).ToArray();

    // `dotnet add reference` writes backslashes, which Path does not split on Linux.
    private IEnumerable<string> Items(string type) =>
        Document
            .Descendants(type)
            .Select(item => ((string)item.Attribute("Include")!).Replace('\\', '/'));
}
