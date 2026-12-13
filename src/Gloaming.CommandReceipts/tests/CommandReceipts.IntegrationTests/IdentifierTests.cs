using System.Text;
using Gloaming.CommandReceipts.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.CommandReceipts.IntegrationTests;

public sealed class IdentifierTests
{
    private const string Rule =
        "Use a nonblank PostgreSQL identifier of at most 63 UTF-8 bytes with no NUL character.";

    public static TheoryData<string> Accepted => [new string('a', 63), new string('é', 31) + "a"];

    public static TheoryData<string> Rejected =>
        [new string('a', 64), new string('é', 32), "receipts\0shadow", "", "   ", "\t\u00A0"];

    [Theory]
    [MemberData(nameof(Accepted))]
    public void MappingKeepsSchemaAndTableNamesOfAtMost63Utf8BytesUnchanged(string name)
    {
        Assert.Equal(63, Encoding.UTF8.GetByteCount(name));

        Assert.Equal(name, new ModelBuilder().ConfigureCommandReceipts(name).Metadata.GetSchema());
        Assert.Equal(
            name,
            new ModelBuilder().ConfigureCommandReceipts("receipts", name).Metadata.GetTableName()
        );
    }

    [Theory]
    [MemberData(nameof(Rejected))]
    public void MappingRejectsInvalidNamesWithTheRuleForThatParameter(string name)
    {
        AssertRule("schema", () => new ModelBuilder().ConfigureCommandReceipts(name));
        AssertRule("table", () => new ModelBuilder().ConfigureCommandReceipts("receipts", name));
    }

    [Fact]
    public void MappingRejectsNullSchemaWithItsParameterName()
    {
        Assert.Throws<ArgumentNullException>("schema", () =>
            new ModelBuilder().ConfigureCommandReceipts(null!)
        );
    }

    private static void AssertRule(string parameter, Action configure)
    {
        var error = Assert.Throws<ArgumentException>(configure);
        Assert.Equal(parameter, error.ParamName);
        Assert.Equal(new ArgumentException(Rule, parameter).Message, error.Message);
    }
}
