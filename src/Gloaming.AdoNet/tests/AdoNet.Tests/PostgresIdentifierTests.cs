using Gloaming.AdoNet.Postgres.StorageAuthoring;

namespace Gloaming.AdoNet.Tests;

public sealed class PostgresIdentifierTests
{
    // 61 letters leave room for "é", two bytes in one character, and not for "€", three bytes.
    private static readonly string Letters = new('a', 61);

    [Fact]
    public void Name_OfExactly63Bytes_IsAccepted()
    {
        PostgresIdentifier.Require(Letters + "é", "schema");

        Assert.True(PostgresIdentifier.IsValid(Letters + "é"));
    }

    [Fact]
    public void Name_OfOneByteMoreInAsManyCharacters_IsRefused()
    {
        AssertRefused(Letters + "€");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t")]
    [InlineData("a\0b")]
    public void Name_ThatIsBlankOrHasANul_IsRefused(string name) => AssertRefused(name);

    [Fact]
    public void Name_ThatIsNull_IsRefusedAsNull()
    {
        Assert.Throws<ArgumentNullException>("schema", () =>
            PostgresIdentifier.Require(null!, "schema")
        );
        Assert.Throws<ArgumentNullException>("identifier", () => PostgresIdentifier.IsValid(null!));
    }

    [Fact]
    public void ParamName_ThatIsNull_IsRefusedAsNull() =>
        Assert.Throws<ArgumentNullException>("paramName", () =>
            PostgresIdentifier.Require("name", null!)
        );

    private static void AssertRefused(string name)
    {
        Assert.False(PostgresIdentifier.IsValid(name));
        Assert.Throws<ArgumentException>("schema", () =>
            PostgresIdentifier.Require(name, "schema")
        );
    }
}
