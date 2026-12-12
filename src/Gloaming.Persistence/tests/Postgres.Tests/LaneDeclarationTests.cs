using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Persistence.Postgres.Tests;

// Exempt-role declarations and lane installation, checked without a database (ADR 0041, G5).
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
        Assert.Throws<ArgumentException>(() =>
            new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL").EnableTenantRowSecurity(
                "accounts",
                "tenant_id",
                Setting,
                exemptRoles: [role]
            )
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
        Assert.Equal(Sql(null), Sql([]));
        Assert.DoesNotContain("gloaming_tenant_exempt", Sql(null), StringComparison.Ordinal);
    }

    [Fact]
    public void MigrationHelpersCreateAndDropTheExemptPolicy()
    {
        string sql = Sql(["z_lane", "a_lane"]);
        Assert.Contains(
            """
            CREATE POLICY gloaming_tenant_exempt ON "app"."accounts" FOR ALL TO "a_lane", "z_lane"
                USING (true) WITH CHECK (true);
            """,
            sql,
            StringComparison.Ordinal
        );
        Assert.True(
            sql.IndexOf("CREATE POLICY gloaming_tenant ON", StringComparison.Ordinal)
                < sql.IndexOf("CREATE POLICY gloaming_tenant_exempt", StringComparison.Ordinal)
        );

        var migration = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        migration.DisableTenantRowSecurity("accounts", "app");
        Assert.StartsWith(
            """
            DROP POLICY IF EXISTS gloaming_tenant_exempt ON "app"."accounts";
            DROP POLICY gloaming_tenant ON "app"."accounts";
            """,
            Assert.IsType<SqlOperation>(Assert.Single(migration.Operations)).Sql,
            StringComparison.Ordinal
        );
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

    private static string Sql(string[]? exemptRoles)
    {
        var migration = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        migration.EnableTenantRowSecurity(
            "accounts",
            "tenant_id",
            Setting,
            "app",
            TenantColumnType.Uuid,
            exemptRoles
        );
        return Assert.IsType<SqlOperation>(Assert.Single(migration.Operations)).Sql;
    }

    // Ownership keys must read a member of a DbContext.
    private sealed class Probe : DbContext
    {
        private Guid Key { get; } = Guid.NewGuid();

        internal void Own(EntityTypeBuilder<Account> entity) =>
            entity.HasTenantOwnership(row => row.TenantId, () => Key, "TenantScope");
    }
}
