using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Gloaming.ArchitectureTests;

// Vendor code lives in a package named for the vendor. A neutral package that checks for a
// provider by name, such as `Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL"`,
// references nothing a dependency rule could see; the name is only a string in its compiled
// code. So these facts read each neutral package's compiled string literals and constants.
public sealed class VendorNeutralityTests
{
    // A package whose name ends in one of these is a vendor's package; every other is neutral.
    private static readonly string[] VendorPackageSuffixes =
    [
        ".Postgres",
        ".SqlServer",
        ".Sqlite",
        ".RabbitMQ",
    ];

    // Database drivers, EF providers and broker clients: package names or name prefixes, matched
    // anywhere in a compiled string.
    private static readonly string[] ProviderPackages =
    [
        "Npgsql",
        "Microsoft.Data.SqlClient",
        "Microsoft.Data.Sqlite",
        "Microsoft.EntityFrameworkCore.SqlServer",
        "Microsoft.EntityFrameworkCore.Sqlite",
        "RabbitMQ",
        "Confluent",
    ];

    public static TheoryData<string> NeutralPackages =>
        new(
            RepositoryProjects
                .Packages.Keys.Where(package =>
                    !VendorPackageSuffixes.Any(suffix =>
                        package.EndsWith(suffix, StringComparison.Ordinal)
                    )
                )
                .Order(StringComparer.Ordinal)
                .ToArray()
        );

    [Theory]
    [MemberData(nameof(NeutralPackages))]
    public void NeutralPackagesNameNoProviderPackageInTheirCompiledStrings(string package)
    {
        string[] named = CompiledStrings(package)
            .Where(text =>
                ProviderPackages.Any(name => text.Contains(name, StringComparison.Ordinal))
            )
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            named.Length == 0,
            $"{package} names a provider package in compiled strings:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, named)
        );
    }

    // String literals (the operands of ldstr, in the user-string heap) and string constants
    // (const fields and default parameter values). Attribute arguments are not read.
    private static List<string> CompiledStrings(string package)
    {
        using var stream = File.OpenRead(Assembly.Load(package).Location);
        using var image = new PEReader(stream);
        var metadata = image.GetMetadataReader();
        List<string> strings = [];

        for (
            var literal = metadata.GetNextHandle(default(UserStringHandle));
            !literal.IsNil;
            literal = metadata.GetNextHandle(literal)
        )
            strings.Add(metadata.GetUserString(literal));

        for (int row = 1; row <= metadata.GetTableRowCount(TableIndex.Constant); row++)
        {
            var constant = metadata.GetConstant(MetadataTokens.ConstantHandle(row));
            if (constant.TypeCode != ConstantTypeCode.String)
                continue;

            var value = metadata.GetBlobReader(constant.Value);
            strings.Add(value.ReadUTF16(value.Length));
        }

        return strings;
    }
}
