using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Persistence.Postgres.Tests;

// Exempt-role declarations and lane installation, checked without a database (ADR 0041).
public sealed class LaneDeclarationTests
{
    private const string Setting = AccountsDatabase.Setting;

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
    public void EveryDeclarationRejectsAnUnsupportedExemptRole(string role)
    {
        var model = new ModelBuilder();
        var entity = Account.Map(model);
        Assert.Throws<ArgumentException>(() =>
            entity.WithRlsPolicy(nameof(Account.TenantId), Setting, [role])
        );
        using var provider = LaneServices();
        Assert.Throws<ArgumentException>(() =>
            new DbContextOptionsBuilder<AccountsLane>().UseRlsLane<AccountsLane>(provider, role)
        );
        Assert.Null(entity.Metadata.FindAnnotation("Gloaming:PostgresTenantRlsSetting"));
    }

    [Fact]
    public void WithRlsRejectsADuplicateOrUnsupportedExemptRoleBeforeSelecting()
    {
        using var probe = new Probe();
        var model = new ModelBuilder();
        var entity = Account.Map(model);
        probe.Own(entity);
        Assert.Throws<ArgumentException>(() =>
            entity.WithRls(Setting, exemptRoles: ["accounts_lane", "accounts_lane"])
        );
        Assert.Throws<ArgumentException>(() => entity.WithRls(Setting, exemptRoles: ["public"]));
        Assert.Throws<ArgumentNullException>(() => entity.WithRls(Setting, exemptRoles: null!));
        Assert.Same(entity, entity.WithRls(Setting, exemptRoles: ["b_lane", "a_lane"]));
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
        entity.WithRlsPolicy(nameof(Account.TenantId), Setting, exemptRoles: []);
        Assert.Null(entity.Metadata.FindAnnotation("Gloaming:PostgresTenantRlsExemptRoles"));
    }

    [Fact]
    public void OneLaneContextTypeUsesOneExemptRolePerOperationScope()
    {
        using var provider = LaneServices();
        using var scope = provider.CreateScope();
        new DbContextOptionsBuilder<AccountsLane>().UseRlsLane<AccountsLane>(
            scope.ServiceProvider,
            "accounts_lane"
        );
        new DbContextOptionsBuilder<AccountsLane>().UseRlsLane<AccountsLane>(
            scope.ServiceProvider,
            "accounts_lane"
        );
        var failure = Assert.Throws<InvalidOperationException>(() =>
            new DbContextOptionsBuilder<AccountsLane>().UseRlsLane<AccountsLane>(
                scope.ServiceProvider,
                "other_lane"
            )
        );
        Assert.Contains("one exempt role", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UseRlsLaneRefusesOptionsThatAlreadyInstallUseRls()
    {
        var services = new ServiceCollection();
        services.AddPostgresRowSecurityLane<AccountsLane>();
        services.AddPostgresTenantRowSecurity<AccountsLane>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var options = new DbContextOptionsBuilder<AccountsLane>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=unused")
            .UseRls<AccountsLane>(scope.ServiceProvider);
        var failure = Assert.Throws<InvalidOperationException>(() =>
            options.UseRlsLane<AccountsLane>(scope.ServiceProvider, "accounts_lane")
        );
        Assert.Contains("either UseRls or UseRlsLane", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UseRlsLaneNeedsItsRegistration()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() =>
            new DbContextOptionsBuilder<AccountsLane>().UseRlsLane<AccountsLane>(
                provider,
                "accounts_lane"
            )
        );
    }

    private static ServiceProvider LaneServices()
    {
        var services = new ServiceCollection();
        services.AddPostgresRowSecurityLane<AccountsLane>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    // Ownership keys must read a member of a DbContext.
    private sealed class Probe : DbContext
    {
        private Guid Key { get; } = Guid.NewGuid();

        internal void Own(EntityTypeBuilder<Account> entity) =>
            entity.HasTenantOwnership(row => row.TenantId, () => Key, "TenantScope");
    }
}
