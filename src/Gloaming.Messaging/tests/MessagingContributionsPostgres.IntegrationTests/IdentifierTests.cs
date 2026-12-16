using System.Text;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Messaging.ContributionsPostgres.IntegrationTests;

public sealed class IdentifierTests
{
    private const string Rule =
        "Use a nonblank PostgreSQL identifier of at most 63 UTF-8 bytes with no NUL, '{' or '}' character.";

    public static TheoryData<string> Accepted => [new string('a', 63), new string('é', 31) + "a"];

    public static TheoryData<string> Rejected =>
        [new string('a', 64), new string('é', 32), "intents\0shadow", "", "   ", "\t\u00A0"];

    // Contribution operations splice the delimited table name into an EF format string, where
    // braces are format items.
    public static TheoryData<string> Braced => ["intents{0}", "intents}"];

    [Theory]
    [MemberData(nameof(Accepted))]
    public void MappingsKeepSchemaAndTableNamesOfAtMost63Utf8BytesUnchanged(string name)
    {
        Assert.Equal(63, Encoding.UTF8.GetByteCount(name));

        Assert.Equal(
            name,
            Map<ContributionSetRecord>(m => m.ConfigurePostgresContributions(name)).GetSchema()
        );
        Assert.Equal(
            name,
            Map<ContributionRecord>(m => m.ConfigurePostgresContributions(name)).GetSchema()
        );
        Assert.Equal(
            name,
            Map<ContributionSetRecord>(m => m.ConfigurePostgresContributions("joining", name))
                .GetTableName()
        );
        Assert.Equal(
            name,
            Map<ContributionRecord>(m =>
                    m.ConfigurePostgresContributions("joining", "contribution_sets", name)
                )
                .GetTableName()
        );
    }

    [Theory]
    [MemberData(nameof(Rejected))]
    [MemberData(nameof(Braced))]
    public void MappingsRejectInvalidNamesWithTheRuleForThatParameter(string name)
    {
        AssertRule("schema", m => m.ConfigurePostgresContributions(name));
        AssertRule("setsTable", m => m.ConfigurePostgresContributions("joining", name));
        AssertRule("contributionsTable", m =>
            m.ConfigurePostgresContributions("joining", "contribution_sets", name)
        );
    }

    [Fact]
    public void MappingsRejectNullSchemasWithTheirParameterName() =>
        Assert.Throws<ArgumentNullException>("schema", () =>
            new ModelBuilder().ConfigurePostgresContributions(null!)
        );

    private static IMutableEntityType Map<TRecord>(Action<ModelBuilder> configure)
    {
        var model = new ModelBuilder();
        configure(model);

        return model.Model.FindEntityType(typeof(TRecord))!;
    }

    private static void AssertRule(string parameter, Action<ModelBuilder> configure)
    {
        var error = Assert.Throws<ArgumentException>(() => configure(new ModelBuilder()));
        Assert.Equal(parameter, error.ParamName);
        Assert.Equal(new ArgumentException(Rule, parameter).Message, error.Message);
    }
}
