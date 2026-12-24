using System.Reflection;
using System.Runtime.CompilerServices;

namespace Gloaming.ArchitectureTests;

// Enforces the Options and Payload in records rules of docs/conventions/dotnet.md on every public
// type of every shipping package.
public sealed class PublicRecordTests
{
    // The host binds this one through IOptions<T>, which mutates it in a callback.
    private const string BoundOptions = "Gloaming.Tenancy.AspNetCore.HttpTenantContextOptions";

    private static readonly string[] CargoNames = ["Payload", "Envelope", "State", "Event"];

    // The generated ToString prints every member. The rule goes by the member's name, enums
    // included, so that it needs no list of exceptions; review covers cargo under another name.
    [Fact]
    public void PublicRecords_WithAPayloadEnvelopeStateOrEvent_DeclareToString()
    {
        string[] printing = ExportedTypes()
            .Where(type =>
                IsRecord(type)
                && type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Any(property => CargoNames.Contains(property.Name))
                && type.GetMethod(nameof(ToString), Type.EmptyTypes)!
                    .IsDefined(typeof(CompilerGeneratedAttribute))
            )
            .Select(type => type.FullName!)
            .ToArray();

        Assert.True(
            printing.Length == 0,
            "Public records whose generated ToString prints their payload:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, printing)
        );
    }

    [Fact]
    public void OptionsTypes_ExceptTheBoundOne_AreSealedRecordsWithInitMembersOnly()
    {
        var options = ExportedTypes()
            .Where(type => type.Name.EndsWith("Options", StringComparison.Ordinal))
            .ToArray();
        string[] violations = options
            .Where(type => type.FullName != BoundOptions)
            .SelectMany(Violations)
            .ToArray();

        Assert.Contains(options, type => type.FullName == BoundOptions);
        Assert.True(
            violations.Length == 0,
            "Options type violations (docs/conventions/dotnet.md, Options):"
                + Environment.NewLine
                + string.Join(Environment.NewLine, violations)
        );
    }

    private static IEnumerable<string> Violations(Type type)
    {
        if (!type.IsSealed || !IsRecord(type))
            yield return $"{type.FullName}: not a sealed record";

        if (
            type.GetConstructors() is not [{ } constructor]
            || constructor.GetParameters() is not []
        )
            yield return $"{type.FullName}: has a constructor with parameters";

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (
                property.SetMethod is { } setter
                && !setter
                    .ReturnParameter.GetRequiredCustomModifiers()
                    .Contains(typeof(IsExternalInit))
            )
                yield return $"{type.FullName}.{property.Name}: has set, not init";
        }
    }

    // The compiler gives every record class this method, and a record struct no mark at all.
    private static bool IsRecord(Type type) => type.GetMethod("<Clone>$") is not null;

    private static IEnumerable<Type> ExportedTypes() =>
        RepositoryProjects
            .Packages.Keys.Order(StringComparer.Ordinal)
            .SelectMany(package => Assembly.Load(package).GetExportedTypes());
}
