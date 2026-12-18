using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Persistence.Postgres.Tests;

// Exempt-role declarations and lane installation, checked without a database (ADR 0041).
public sealed class LaneDeclarationTests
{
    public static TheoryData<string> UnsupportedRoles =>
        new()
        {
            "",
            "Lane",
            "lane-role",
            "1lane",
            "lane role",
            "\"lane\"",
            "public",
            "none",
            "pg_read_all_data",
            new string('a', 64),
        };

    [Theory]
    [MemberData(nameof(UnsupportedRoles))]
    public async Task EveryDeclarationRejectsAnUnsupportedExemptRole(string role)
    {
        var model = new ModelBuilder();
        var entity = Account.Map(model);
        Assert.Throws<ArgumentException>(() =>
            entity.WithRlsPolicy(nameof(Account.TenantId), [role])
        );
        var services = new ServiceCollection();
        Assert.Throws<ArgumentException>(() =>
            services.AddPostgresRowSecurityLane<AccountsLane>(role)
        );
        Assert.Empty(services);
        // The lane verifier refuses it before connecting.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            TenantRowSecurityInventory.VerifyLaneAsync(
                "Host=127.0.0.1;Port=1;Database=unused",
                role,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Null(entity.Metadata.FindAnnotation("Gloaming:PostgresTenantRls"));
    }

    [Fact]
    public void WithRlsRejectsADuplicateOrUnsupportedExemptRoleBeforeSelecting()
    {
        using var probe = new Probe();
        var model = new ModelBuilder();
        var entity = Account.Map(model);
        probe.Own(entity);
        Assert.Throws<ArgumentException>(() =>
            entity.WithRls(exemptRoles: ["accounts_lane", "accounts_lane"])
        );
        Assert.Throws<ArgumentException>(() => entity.WithRls(exemptRoles: ["public"]));
        Assert.Null(entity.Metadata.FindAnnotation("Gloaming:PostgresTenantRls"));
        Assert.Same(entity, entity.WithRls(exemptRoles: ["b_lane", "a_lane"]));
        Assert.Equal(
            ["a_lane", "b_lane"],
            Assert.IsType<string[]>(
                entity.Metadata.FindAnnotation("Gloaming:PostgresTenantRlsExemptRoles")?.Value
            )
        );
    }

    [Fact]
    public void WithoutExemptRolesNoExemptPolicyIsDeclared()
    {
        var model = new ModelBuilder();
        var entity = Account.Map(model);
        entity.WithRlsPolicy(nameof(Account.TenantId), exemptRoles: []);
        Assert.Null(entity.Metadata.FindAnnotation("Gloaming:PostgresTenantRlsExemptRoles"));
    }

    [Fact]
    public void UseRlsLaneRefusesOptionsThatAlreadyInstallUseRls()
    {
        var services = new ServiceCollection();
        services.AddPostgresRowSecurityLane<AccountsLane>("accounts_lane");
        services.AddPostgresTenantRowSecurity<AccountsLane>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var options = new DbContextOptionsBuilder<AccountsLane>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=unused")
            .UseRls<AccountsLane>(scope.ServiceProvider);
        var failure = Assert.Throws<InvalidOperationException>(() =>
            options.UseRlsLane<AccountsLane>(scope.ServiceProvider)
        );
        Assert.Contains("either UseRls or UseRlsLane", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UseRlsLaneNeedsItsRegistration()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() =>
            new DbContextOptionsBuilder<AccountsLane>().UseRlsLane<AccountsLane>(provider)
        );
    }

    // Ownership keys must read a member of a DbContext.
    private sealed class Probe : DbContext
    {
        private Guid Key { get; } = Guid.NewGuid();

        internal void Own(EntityTypeBuilder<Account> entity) =>
            entity.HasTenantOwnership(row => row.TenantId, () => Key, "TenantScope");
    }
}
