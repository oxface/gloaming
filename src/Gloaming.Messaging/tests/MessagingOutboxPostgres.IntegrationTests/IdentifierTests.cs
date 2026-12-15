using System.Text;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class IdentifierTests
{
    private const string Rule =
        "Use a nonblank PostgreSQL identifier of at most 63 UTF-8 bytes with no NUL, '{' or '}' character.";

    private const string RecurrenceRule =
        "Use a nonblank PostgreSQL identifier of at most 63 UTF-8 bytes with no NUL character.";

    public static TheoryData<string> Accepted => [new string('a', 63), new string('é', 31) + "a"];

    public static TheoryData<string> Rejected =>
        [new string('a', 64), new string('é', 32), "intents\0shadow", "", "   ", "\t\u00A0"];

    // Due-intent and contribution operations splice the delimited table name into an EF format
    // string, where braces are format items.
    public static TheoryData<string> Braced => ["intents{0}", "intents}"];

    [Theory]
    [MemberData(nameof(Accepted))]
    public void MappingsKeepSchemaAndTableNamesOfAtMost63Utf8BytesUnchanged(string name)
    {
        Assert.Equal(63, Encoding.UTF8.GetByteCount(name));

        Assert.Equal(
            name,
            Map<DueIntentRecord>(m => m.ConfigurePostgresDueIntents(name)).GetSchema()
        );
        Assert.Equal(
            name,
            Map<DueIntentRecord>(m => m.ConfigurePostgresDueIntents("timers", name)).GetTableName()
        );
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
        Assert.Equal(
            name,
            Map<RecurringIntentRecord>(m => m.ConfigurePostgresRecurrence(name)).GetSchema()
        );
        Assert.Equal(
            name,
            Map<RecurringIntentRecord>(m => m.ConfigurePostgresRecurrence("timers", name))
                .GetTableName()
        );
    }

    [Theory]
    [MemberData(nameof(Rejected))]
    public void MappingsRejectInvalidNamesWithTheRuleForThatParameter(string name)
    {
        AssertDueIntentAndContributionRule(name);
        AssertRule("schema", m => m.ConfigurePostgresRecurrence(name), RecurrenceRule);
        AssertRule("table", m => m.ConfigurePostgresRecurrence("timers", name), RecurrenceRule);
    }

    [Theory]
    [MemberData(nameof(Braced))]
    public void DueIntentAndContributionMappingsRejectBracedNames(string name) =>
        AssertDueIntentAndContributionRule(name);

    [Fact]
    public void MappingsRejectNullSchemasWithTheirParameterName()
    {
        Assert.Throws<ArgumentNullException>("schema", () =>
            new ModelBuilder().ConfigurePostgresDueIntents(null!)
        );
        Assert.Throws<ArgumentNullException>("schema", () =>
            new ModelBuilder().ConfigurePostgresContributions(null!)
        );
        Assert.Throws<ArgumentNullException>("schema", () =>
            new ModelBuilder().ConfigurePostgresRecurrence(null!)
        );
    }

    private static IMutableEntityType Map<TRecord>(Action<ModelBuilder> configure)
    {
        var model = new ModelBuilder();
        configure(model);

        return model.Model.FindEntityType(typeof(TRecord))!;
    }

    private static void AssertDueIntentAndContributionRule(string name)
    {
        AssertRule("schema", m => m.ConfigurePostgresDueIntents(name), Rule);
        AssertRule("table", m => m.ConfigurePostgresDueIntents("timers", name), Rule);
        AssertRule("schema", m => m.ConfigurePostgresContributions(name), Rule);
        AssertRule("setsTable", m => m.ConfigurePostgresContributions("joining", name), Rule);
        AssertRule(
            "contributionsTable",
            m => m.ConfigurePostgresContributions("joining", "contribution_sets", name),
            Rule
        );
    }

    private static void AssertRule(string parameter, Action<ModelBuilder> configure, string rule)
    {
        var error = Assert.Throws<ArgumentException>(() => configure(new ModelBuilder()));
        Assert.Equal(parameter, error.ParamName);
        Assert.Equal(new ArgumentException(rule, parameter).Message, error.Message);
    }
}
