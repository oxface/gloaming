using Gloaming.AdoNet.SqlServer.StorageAuthoring;

namespace Gloaming.AdoNet.Tests;

public sealed class SqlServerConstraintNameTests
{
    [Fact]
    public void Name_ThatFits_HoldsTheTablesName() =>
        Assert.Equal(
            "ck_work_format_version",
            SqlServerConstraintName.Of("ck_", "work", "_format_version")
        );

    [Fact]
    public void Name_ThatIsTooLong_KeepsItsEnd() =>
        Assert.Equal(
            $"ck_{new string('a', 123)}_x",
            SqlServerConstraintName.Of("ck_", new('a', 124), "_x")
        );

    // The 125th character that would remain is the first half of the pair.
    [Fact]
    public void Name_CutInsideASurrogatePair_LosesThePair() =>
        Assert.Equal(
            $"pk_{new string('a', 124)}",
            SqlServerConstraintName.Of("pk_", $"{new string('a', 124)}\uD83D\uDE00")
        );

    [Fact]
    public void ClosingBracket_InTheTablesName_BecomesAParenthesis()
    {
        Assert.Equal("pk_a)b", SqlServerConstraintName.Of("pk_", "a]b"));
        Assert.NotEqual(
            SqlServerConstraintName.Of("pk_", "ab"),
            SqlServerConstraintName.Of("pk_", "a]b")
        );
    }

    [Fact]
    public void StartAndEnd_ThatLeaveNoRoom_AreRefused()
    {
        string start = new('s', 100);

        Assert.Equal(
            $"{start}t{new string('e', 27)}",
            SqlServerConstraintName.Of(start, "table", new('e', 27))
        );
        Assert.Throws<ArgumentException>("end", () =>
            SqlServerConstraintName.Of(start, "table", new('e', 28))
        );
    }

    [Theory]
    [InlineData("start", null, "", "")]
    [InlineData("table", "", null, "")]
    [InlineData("end", "", "", null)]
    public void Part_ThatIsNull_IsRefusedAsNull(
        string part,
        string? start,
        string? table,
        string? end
    ) =>
        Assert.Throws<ArgumentNullException>(part, () =>
            SqlServerConstraintName.Of(start!, table!, end!)
        );
}
