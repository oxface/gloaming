using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Tenancy.Postgres.Tests;

// Exempt-role declarations, and what the lane verifier and its registration refuse, checked without a
// database (ADR 0041).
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
            "la\0ne",
            "\"lane\"",
            "public",
            "none",
            "pg_read_all_data",
            new string('a', 64),
        };

    [Theory]
    [MemberData(nameof(UnsupportedRoles))]
    public async Task UnsupportedExemptRole_InAPolicyDeclarationOrALanesVerificationOrRegistration_IsRejected(
        string role
    )
    {
        var model = new ModelBuilder();
        var entity = Account.Map(model);
        Assert.Throws<ArgumentException>(() =>
            entity.HasRlsPolicy(nameof(Account.TenantId), [role])
        );
        // The lane verifier refuses it before it uses the connection, whose being closed it would
        // refuse otherwise.
        await using var closed = new NpgsqlConnection();
        await Assert.ThrowsAsync<ArgumentException>("exemptRole", () =>
            TenantRls.VerifyLaneAsync(closed, role, TestContext.Current.CancellationToken)
        );
        var services = new ServiceCollection();
        Assert.Throws<ArgumentException>("exemptRole", () =>
            services.AddPostgresTenantRlsLane<AccountsLane>(role)
        );
        Assert.Empty(services);
        Assert.Null(entity.Metadata.FindAnnotation("Gloaming:PostgresTenantRls"));
    }

    // A dropped second call would hide that its role is not verified.
    [Theory]
    [InlineData("accounts_lane")]
    [InlineData("other_lane")]
    public void LaneRegistration_RepeatedForOneStoreKey_IsRejectedByTheKeysName(string role)
    {
        var services = new ServiceCollection();
        services.AddPostgresTenantRlsLane<AccountsLane>("accounts_lane");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            services.AddPostgresTenantRlsLane<AccountsLane>(role)
        );

        Assert.Contains(typeof(AccountsLane).ToString(), failure.Message, StringComparison.Ordinal);
        Assert.Single(services);
        services.AddPostgresTenantRlsLane<Probe>(role);
        Assert.Equal(2, services.Count);
    }

    [Fact]
    public void ExemptRoles_WithADuplicateOrPublic_AreRejectedBeforeTheTableIsSelected()
    {
        using var probe = new Probe();
        var model = new ModelBuilder();
        var entity = Account.Map(model);
        probe.Own(entity);
        Assert.Throws<ArgumentException>(() =>
            entity.HasRls(exemptRoles: ["accounts_lane", "accounts_lane"])
        );
        Assert.Throws<ArgumentException>(() => entity.HasRls(exemptRoles: ["public"]));
        Assert.Null(entity.Metadata.FindAnnotation("Gloaming:PostgresTenantRls"));
        Assert.Same(entity, entity.HasRls(exemptRoles: ["b_lane", "a_lane"]));
        Assert.Equal(
            ["a_lane", "b_lane"],
            Assert.IsType<string[]>(
                entity.Metadata.FindAnnotation("Gloaming:PostgresTenantRlsExemptRoles")?.Value
            )
        );
    }

    [Fact]
    public void ExemptPolicy_WithNoExemptRoles_IsNotDeclared()
    {
        var model = new ModelBuilder();
        var entity = Account.Map(model);
        entity.HasRlsPolicy(nameof(Account.TenantId), exemptRoles: []);
        Assert.Null(entity.Metadata.FindAnnotation("Gloaming:PostgresTenantRlsExemptRoles"));
    }

    // Ownership keys must read a member of a DbContext.
    private sealed class Probe : DbContext
    {
        private Guid Key { get; } = Guid.NewGuid();

        internal void Own(EntityTypeBuilder<Account> entity) =>
            entity.HasTenantOwnership(row => row.TenantId, () => Key, "TenantScope");
    }
}
