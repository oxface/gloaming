using Gloaming.AdoNet.SqlServer.StorageAuthoring;

namespace Gloaming.AdoNet.Tests;

public sealed class SqlServerIdentifierTests
{
    // SQL Server counts UTF-16 code units, so "€" counts as one.
    private static readonly string Longest = new('€', 128);

    [Fact]
    public void Name_OfExactly128Characters_IsAccepted() =>
        SqlServerIdentifier.Require(Longest, "schema");

    [Fact]
    public void Name_OfOneCharacterMore_IsRefused() => AssertRefused(Longest + "a");

    [Fact]
    public void Name_EndingInASurrogatePair_CountsBothCodeUnits()
    {
        SqlServerIdentifier.Require(new string('a', 126) + "😀", "schema");

        AssertRefused(new string('a', 127) + "😀");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t")]
    [InlineData("a\0b")]
    public void Name_ThatIsBlankOrHasANul_IsRefused(string name) => AssertRefused(name);

    [Fact]
    public void Name_ThatIsNull_IsRefusedAsNull() =>
        Assert.Throws<ArgumentNullException>("schema", () =>
            SqlServerIdentifier.Require(null!, "schema")
        );

    [Fact]
    public void ParamName_ThatIsNull_IsRefusedAsNull() =>
        Assert.Throws<ArgumentNullException>("paramName", () =>
            SqlServerIdentifier.Require("name", null!)
        );

    private static void AssertRefused(string name) =>
        Assert.Throws<ArgumentException>("schema", () =>
            SqlServerIdentifier.Require(name, "schema")
        );
}
