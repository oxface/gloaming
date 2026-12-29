using Gloaming.AdoNet.Postgres.StorageAuthoring;

namespace Gloaming.AdoNet.Tests;

// The expected names follow PostgreSQL's rule by hand; the mapping suites compare them with the names
// that a database gives.
public sealed class PostgresDefaultNameTests
{
    [Theory]
    [InlineData("outbox", "", "pkey", "outbox_pkey")]
    [InlineData("outbox", "queued_at_id", "idx", "outbox_queued_at_id_idx")]
    public void Name_ThatFits_JoinsItsPartsWhole(
        string table,
        string columns,
        string label,
        string name
    ) => Assert.Equal(name, PostgresDefaultName.Of(table, columns, label));

    // 63 bytes less "_idx" and one separator leave 58 for both.
    [Theory]
    [InlineData(40, 40, 29, 29)]
    [InlineData(60, 10, 48, 10)]
    [InlineData(10, 60, 10, 48)]
    public void Name_ThatIsTooLong_LosesTheBytesOfItsLongerPart(
        int table,
        int columns,
        int keptTable,
        int keptColumns
    )
    {
        string name = PostgresDefaultName.Of(new('t', table), new('c', columns), "idx");

        Assert.Equal($"{new string('t', keptTable)}_{new string('c', keptColumns)}_idx", name);
        Assert.Equal(63, name.Length);
    }

    // 58 bytes remain for the table's name, and the 58th is the first of the two of an "é".
    [Fact]
    public void Name_CutInsideACharacter_LosesTheWholeCharacter() =>
        Assert.Equal(
            $"a{new string('é', 28)}_pkey",
            PostgresDefaultName.Of($"a{new string('é', 30)}", "", "pkey")
        );

    [Fact]
    public void Label_Over61Bytes_IsRefused()
    {
        Assert.Equal($"__{new string('l', 61)}", PostgresDefaultName.Of("t", "c", new('l', 61)));

        AssertRefused("label", "t", "c", new('l', 62));
    }

    [Fact]
    public void Part_OutsideAscii_IsRefused()
    {
        AssertRefused("columns", "t", "é", "idx");
        AssertRefused("label", "t", "c", "é");
    }

    [Theory]
    [InlineData("table", null, "", "")]
    [InlineData("columns", "", null, "")]
    [InlineData("label", "", "", null)]
    public void Part_ThatIsNull_IsRefusedAsNull(
        string part,
        string? table,
        string? columns,
        string? label
    ) =>
        Assert.Throws<ArgumentNullException>(part, () =>
            PostgresDefaultName.Of(table!, columns!, label!)
        );

    private static void AssertRefused(string part, string table, string columns, string label) =>
        Assert.Throws<ArgumentException>(part, () => PostgresDefaultName.Of(table, columns, label));
}
