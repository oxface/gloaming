using System.Text;
using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Messaging.RecurrencePostgres.IntegrationTests;

public sealed class IdentifierTests
{
    private const string Rule =
        "Use a nonblank PostgreSQL identifier of at most 63 UTF-8 bytes with no NUL character.";

    public static TheoryData<string> Accepted => [new string('a', 63), new string('é', 31) + "a"];

    public static TheoryData<string> Rejected =>
        [new string('a', 64), new string('é', 32), "intents\0shadow", "", "   ", "\t\u00A0"];

    [Theory]
    [MemberData(nameof(Accepted))]
    public void MappingsKeepSchemaAndTableNamesOfAtMost63Utf8BytesUnchanged(string name)
    {
        Assert.Equal(63, Encoding.UTF8.GetByteCount(name));

        Assert.Equal(name, Map(m => m.ConfigurePostgresRecurrence(name)).GetSchema());
        Assert.Equal(name, Map(m => m.ConfigurePostgresRecurrence("timers", name)).GetTableName());
    }

    [Theory]
    [MemberData(nameof(Rejected))]
    public void MappingsRejectInvalidNamesWithTheRuleForThatParameter(string name)
    {
        AssertRule("schema", m => m.ConfigurePostgresRecurrence(name));
        AssertRule("table", m => m.ConfigurePostgresRecurrence("timers", name));
    }

    [Fact]
    public void MappingsRejectNullSchemasWithTheirParameterName() =>
        Assert.Throws<ArgumentNullException>("schema", () =>
            new ModelBuilder().ConfigurePostgresRecurrence(null!)
        );

    private static IMutableEntityType Map(Action<ModelBuilder> configure)
    {
        var model = new ModelBuilder();
        configure(model);

        return model.Model.FindEntityType(typeof(RecurringIntentRecord))!;
    }

    private static void AssertRule(string parameter, Action<ModelBuilder> configure)
    {
        var error = Assert.Throws<ArgumentException>(() => configure(new ModelBuilder()));
        Assert.Equal(parameter, error.ParamName);
        Assert.Equal(new ArgumentException(Rule, parameter).Message, error.Message);
    }
}
