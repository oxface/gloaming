using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Tenancy.Behaviour;

// For the databases whose default collation compares text exactly, PostgreSQL and SQLite. SQL
// Server's does not; SqlServerTextOwnerTests has what happens there.
public abstract class ExactTextOwnerBehaviour(TestDatabase provider) : TextOwnerProof(provider)
{
    [Theory]
    [InlineData("ALPHA")]
    [InlineData("alpha ")]
    public async Task ReadFilter_OwnerDifferingOnlyInCaseOrTrailingSpaces_HidesTheRow(string reader)
    {
        var options = await SeedAsync();
        await using var other = new NoteContext(options, reader);
        Assert.Empty(await other.Set<NoteRow>().ToArrayAsync(Token));
    }
}
