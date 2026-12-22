using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace Gloaming.ArchitectureTests;

public sealed class PublicDocumentationTests
{
    // The compiler reports a missing <param> (CS1573) only when another parameter of the same
    // member is documented, so a positional record with a summary alone builds without warning.
    [Fact]
    public void PublicPositionalRecords_InShippingPackages_DocumentEveryParameter()
    {
        string[] undocumented = RepositoryProjects
            .Packages.Keys.Order(StringComparer.Ordinal)
            .SelectMany(UndocumentedPositionalParameters)
            .ToArray();

        Assert.True(
            undocumented.Length == 0,
            "Positional record parameters without <param>:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, undocumented)
        );
    }

    private static IEnumerable<string> UndocumentedPositionalParameters(string package)
    {
        var assembly = Assembly.Load(package);
        var members = XDocument
            .Load(Path.ChangeExtension(assembly.Location, ".xml"))
            .Descendants("member")
            .ToDictionary(member => (string)member.Attribute("name")!, StringComparer.Ordinal);

        foreach (var type in assembly.GetExportedTypes())
        {
            // Only a positional record gets a compiler-generated Deconstruct, with one out
            // parameter per positional parameter.
            var deconstruct = type.GetMethods(
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )
                .SingleOrDefault(method =>
                    method.Name == "Deconstruct"
                    && method.IsDefined(typeof(CompilerGeneratedAttribute))
                );
            if (deconstruct is null)
                continue;

            string name = type.FullName!.Replace('+', '.');
            HashSet<string?> documented = members.TryGetValue("T:" + name, out var member)
                ?
                [
                    .. member
                        .Elements("param")
                        .Where(param => !string.IsNullOrWhiteSpace(param.Value))
                        .Select(param => (string?)param.Attribute("name")),
                ]
                : [];

            foreach (var parameter in deconstruct.GetParameters())
            {
                if (!documented.Contains(parameter.Name))
                    yield return $"{package}: {name}({parameter.Name})";
            }
        }
    }
}
