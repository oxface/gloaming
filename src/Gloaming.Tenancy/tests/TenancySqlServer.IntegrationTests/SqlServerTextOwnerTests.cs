using Gloaming.Tenancy.Behaviour;
using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Tenancy.SqlServer.IntegrationTests;

// SQL Server's default collation ignores case, and its = ignores trailing spaces under every
// collation, so a reader whose owner differs only so reads the row. The save guard compares owners
// exactly and refuses the reader's change to it as a foreign owner's.
public sealed class SqlServerTextOwnerTests(SqlServerFixture sqlServer)
    : TextOwnerProof(new SqlServerDatabase(sqlServer))
{
    [Theory]
    [InlineData("ALPHA")]
    [InlineData("alpha ")]
    public async Task Edit_ByAnOwnerDifferingOnlyInCaseOrTrailingSpaces_ReadsTheRowButIsRefusedAsForeign(
        string reader
    )
    {
        var options = await SeedAsync();
        await using var other = new NoteContext(options, reader);
        var row = Assert.Single(await other.Set<NoteRow>().ToArrayAsync(Token));
        row.Text = "changed";
        var failure = await Assert.ThrowsAsync<TenantOwnershipException>(() =>
            other.SaveChangesAsync(Token)
        );
        Assert.Equal(TenantOwnershipFailure.ForeignOwner, failure.Reason);
    }
}
