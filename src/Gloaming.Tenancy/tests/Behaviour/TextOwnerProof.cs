using Gloaming.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.Behaviour;

// One stored note whose owner is the text "alpha". The read filter is a key comparison that the
// database evaluates, so the owner column's collation decides which readers it matches.
public abstract class TextOwnerProof(TestDatabase provider)
{
    private const string Alpha = "alpha";

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected async Task<DbContextOptions> SeedAsync()
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        var options = provider.Use(new DbContextOptionsBuilder(), connection).Options;
        await using var alpha = new NoteContext(options, Alpha);
        await alpha.Database.EnsureCreatedAsync(Token);
        alpha.Add(new NoteRow { Id = Guid.NewGuid(), Organization = Alpha });
        await alpha.SaveChangesAsync(Token);
        return options;
    }

    protected sealed class NoteRow
    {
        public Guid Id { get; set; }
        public string Organization { get; set; } = "";
        public string Text { get; set; } = "";
    }

    // Notes owned by text organizations, read and written as the given one.
    protected sealed class NoteContext(DbContextOptions options, string organization)
        : DbContext(options)
    {
        private static readonly ServiceProvider Capabilities = new ServiceCollection()
            .AddTenantOwnershipSaveGuard<NoteContext>()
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
            optionsBuilder.UseGloamingSaveCoordinator<NoteContext>(Capabilities);
    }
}
