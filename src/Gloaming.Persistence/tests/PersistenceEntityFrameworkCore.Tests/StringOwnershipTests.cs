using Gloaming.Persistence.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Persistence.EntityFrameworkCore.Tests;

// Reference-typed owners can be absent; an owner can also participate in a composite principal key.
public sealed class StringOwnershipTests
{
    private const string Alpha = "alpha";

    [Fact]
    public void MissingOwnerFailsWithoutAutomaticPopulation()
    {
        using var context = new CustomerContext(Options());
        var row = new NoteRow { Id = Guid.NewGuid(), Organization = null! };
        context.Add(row);
        var failure = Assert.Throws<TenantOwnershipException>(() =>
            context.ValidateDetectedTenantChanges(() => Alpha)
        );
        Assert.Equal(TenantOwnershipFailure.MissingOwner, failure.Reason);
        Assert.Null(row.Organization);
    }

    [Fact]
    public void DetachedEditPassesTheGuardWhenOwnershipIsPartOfAnAlternateKey()
    {
        using var context = new CustomerContext(Options());
        var row = new CustomerRow
        {
            Id = Guid.NewGuid(),
            Organization = Alpha,
            DisplayName = "Renamed",
        };
        context.Update(row);
        Assert.True(
            context
                .Model.FindEntityType(typeof(CustomerRow))!
                .FindProperty(nameof(CustomerRow.Organization))!
                .IsKey()
        );
        context.ValidateDetectedTenantChanges(() => Alpha);
        Assert.Equal(EntityState.Modified, context.Entry(row).State);
    }

    private static DbContextOptions Options() =>
        new DbContextOptionsBuilder()
            .UseNpgsql("Host=localhost;Database=not_opened;Username=not_used;Password=***")
            .Options;

    private sealed class CustomerRow
    {
        public Guid Id { get; set; }
        public string Organization { get; set; } = "";
        public string DisplayName { get; set; } = "";
    }

    private sealed class NoteRow
    {
        public Guid Id { get; set; }
        public string Organization { get; set; } = "";
    }

    private sealed class CustomerContext(DbContextOptions options) : DbContext(options)
    {
        private string RequiredOrganization { get; } = Alpha;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var customer = modelBuilder.Entity<CustomerRow>();
            customer.HasKey(row => row.Id);
            customer.HasAlternateKey(row => new { row.Organization, row.Id });
            customer.Property(row => row.Id).ValueGeneratedNever();
            var note = modelBuilder.Entity<NoteRow>();
            note.HasKey(row => row.Id);
            note.Property(row => row.Id).ValueGeneratedNever();
            note.HasTenantOwnership(
                row => row.Organization,
                () => RequiredOrganization,
                "NoteScope"
            );
            customer.HasTenantOwnership(
                row => row.Organization,
                () => RequiredOrganization,
                "OrganizationScope"
            );
        }
    }
}
