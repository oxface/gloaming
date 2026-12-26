using Microsoft.EntityFrameworkCore;

namespace Gloaming.Tenancy.Postgres.Tests;

// The lane: an ordinary context with no HasTenantOwnership, no HasRls or HasRlsPolicy and no
// migrations of its own, connected with the lane login. It refuses a tenant-selected operation
// itself, as the README's recipe does, because it reads every tenant's rows.
internal sealed class AccountsLane : DbContext
{
    public AccountsLane(DbContextOptions<AccountsLane> options, ITenantContextAccessor tenancy)
        : base(options)
    {
        if (tenancy.Current.Tenant is not null)
            throw new InvalidOperationException(
                "AccountsLane requires TenantContext.Tenantless()."
            );
    }

    internal DbSet<Account> Accounts => Set<Account>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        Account.Map(modelBuilder).ToTable(table => table.ExcludeFromMigrations());
}
