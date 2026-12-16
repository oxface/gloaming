using Gloaming.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Persistence.TestSupport;

// A text owner on each database: the read filter is a key comparison the database evaluates, so
// the owner column's collation decides what it matches; each database suite derives it once.
public abstract class TextOwnerCollationTests(TestDatabase provider)
{
    private const string Alpha = "alpha";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // PostgreSQL and SQLite compare text exactly by default. SQL Server's default collation
    // ignores case, and its = ignores trailing spaces under every collation, so there a reader
    // whose owner differs only so reads the row; save validation compares owners exactly and
    // refuses the reader's change to it as a foreign owner's.
    [Theory]
    [InlineData("ALPHA")]
    [InlineData("alpha ")]
    public async Task ReadFilter_OwnerDifferingOnlyInCaseOrTrailingSpaces_FollowsTheColumnCollation(
        string reader
    )
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        var options = provider.Use(new DbContextOptionsBuilder(), connection).Options;
        await using (var alpha = new NoteContext(options, Alpha))
        {
            await alpha.Database.EnsureCreatedAsync(Token);
            alpha.Add(new NoteRow { Id = Guid.NewGuid(), Organization = Alpha });
            await alpha.SaveChangesAsync(Token);
        }

        await using var other = new NoteContext(options, reader);
        var visible = await other.Set<NoteRow>().ToArrayAsync(Token);
        if (!provider.DefaultCollationIgnoresCase)
        {
            Assert.Empty(visible);
            return;
        }

        var row = Assert.Single(visible);
        row.Text = "changed";
        var failure = await Assert.ThrowsAsync<TenantOwnershipException>(() =>
            other.SaveChangesAsync(Token)
        );
        Assert.Equal(TenantOwnershipFailure.ForeignOwner, failure.Reason);
    }

    private sealed class NoteRow
    {
        public Guid Id { get; set; }
        public string Organization { get; set; } = "";
        public string Text { get; set; } = "";
    }

    // Notes owned by text organizations, read and written as the given one.
    private sealed class NoteContext(DbContextOptions options, string organization)
        : DbContext(options)
    {
        private static readonly ServiceProvider Capabilities = new ServiceCollection()
            .AddTenantOwnershipValidation<NoteContext, string>(context => context.Organization)
            .BuildServiceProvider();

        internal string Organization { get; } = organization;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var note = modelBuilder.Entity<NoteRow>();
            note.HasKey(row => row.Id);
            note.Property(row => row.Id).ValueGeneratedNever();
            note.HasTenantOwnership(row => row.Organization, () => Organization, "NoteScope");
        }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.ConfigureGloamingCapabilities<NoteContext>(Capabilities);
    }
}
