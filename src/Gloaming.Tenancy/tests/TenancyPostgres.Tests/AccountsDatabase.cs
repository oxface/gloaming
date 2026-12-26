using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Tenancy.Postgres.Tests;

// Executable lane consumer. The tenant context owns the accounts table, its migrations and its
// policies, and declares the lane's exempt role. The lane context maps the same table without
// ownership, excludes it from migrations and connects with a separate login that inherits the
// exempt role. The ordinary runtime login is not a member of that role.
internal sealed class AccountsDatabase(
    DbContextOptions<AccountsDatabase> options,
    ITenantContextAccessor tenancy
) : DbContext(options)
{
    internal const string Setting = "consumer.tenant_id";

    // Roles are cluster-wide and the cached model declares this one, so each test process has
    // its own: assemblies that share a server cannot drop each other's.
    internal static readonly string LaneRole = "accounts_lane_" + Guid.NewGuid().ToString("N");
    internal static readonly Guid Alpha = Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff");
    internal static readonly Guid Beta = Guid.Parse("0b1d6c1e-5c49-4f43-9b47-2a8f1f7e2c10");
    internal static readonly Guid AlphaAccount = Guid.Parse("a0000000-0000-0000-0000-00000000000a");
    internal static readonly Guid BetaAccount = Guid.Parse("b0000000-0000-0000-0000-00000000000b");

    internal Guid RequiredTenant => Guid.Parse(tenancy.Current.RequireTenant().Value);
    internal DbSet<Account> Accounts => Set<Account>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var accounts = Account.Map(modelBuilder);
        accounts
            .HasTenantOwnership(row => row.TenantId, () => RequiredTenant, "TenantScope")
            .HasRls(exemptRoles: [LaneRole]);
        modelBuilder.HasRlsSetting(Setting);
    }
}
