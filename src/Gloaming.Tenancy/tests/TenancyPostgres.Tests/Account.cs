using Microsoft.EntityFrameworkCore;

namespace Gloaming.Tenancy.Postgres.Tests;

internal sealed class Account
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Name { get; set; } = "";

    internal static Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<Account> Map(
        ModelBuilder modelBuilder
    )
    {
        var accounts = modelBuilder.Entity<Account>();
        accounts.ToTable("accounts", "workspace");
        accounts.HasKey(row => row.Id);
        accounts.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        accounts.Property(row => row.TenantId).HasColumnName("tenant_id");
        accounts.Property(row => row.Name).HasColumnName("name");
        return accounts;
    }
}
