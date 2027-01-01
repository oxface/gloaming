using Gloaming.StorageVerification;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Tenancy.Postgres.Tests;

// The one storage verification over a lane's registration, which has a store key of its own because a
// lane has another login. What each rule finds is proved in LaneTests, and what the connection must be
// in VerificationConnectionTests: both ways to verify share the rules and the refusals.
[Collection(nameof(LaneProof))]
public sealed class RegisteredLaneTests(PostgreSqlFixture postgres)
{
    private static readonly string Name = $"tenant row security lane of {typeof(AccountsLane)}";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Each on a connection of its own login, in one application.
    [Fact]
    public async Task LaneAndTenantContext_EachUnderItsOwnStoreKey_PassVerificationOnTheirLogins()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using var services = Services();
        await using var lane = await OpenAsync(proof.Lane);
        await using var runtime = await OpenAsync(proof.Runtime);

        Assert.Equal([Name], await services.VerifyGloamingStorageAsync<AccountsLane>(lane, Token));
        Assert.Equal(
            [$"tenant row security of {typeof(AccountsDatabase)}"],
            await services.VerifyGloamingStorageAsync<AccountsDatabase>(runtime, Token)
        );
    }

    // Two faults: the registration has to report every line that the verifier does.
    [Fact]
    public async Task LaneLogin_NotDependingOnTheExemptPolicy_FailsVerificationByEveryViolation()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await proof.Database.AdminSqlAsync(
            $"ALTER ROLE \"{proof.LaneLogin}\" BYPASSRLS; REVOKE {AccountsDatabase.LaneRole} FROM \"{proof.LaneLogin}\"",
            Token
        );
        await using var services = Services();
        await using var lane = await OpenAsync(proof.Lane);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<AccountsLane>(lane, Token)
        );

        var violations = await TenantRls.CheckLaneSessionAsync(
            lane,
            AccountsDatabase.LaneRole,
            Token
        );
        Assert.Equal(2, violations.Count);
        Assert.Equal(
            violations.Select(violation => $"{Name}: {violation}"),
            failure.Message.Split("\n- ")[1..]
        );
    }

    // A lane that is configured with the runtime login by mistake.
    [Fact]
    public async Task RuntimeLogin_VerifiedUnderTheLanesKey_FailsVerificationByItsNameAndTheRole()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using var services = Services();
        await using var runtime = await OpenAsync(proof.Runtime);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<AccountsLane>(runtime, Token)
        );

        string line = Assert.Single(failure.Message.Split("\n- ")[1..]);
        Assert.Contains(proof.Role, line, StringComparison.Ordinal);
        Assert.Contains(AccountsDatabase.LaneRole, line, StringComparison.Ordinal);
    }

    private static ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddScoped<ITenantContextAccessor, TenantContextAccessor>();
        services.AddDbContext<AccountsDatabase>(options =>
            options.UseNpgsql("Host=unused.invalid")
        );
        services.AddPostgresTenantRls<AccountsDatabase>();
        services.AddPostgresTenantRlsLane<AccountsLane>(AccountsDatabase.LaneRole);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Token);
        return connection;
    }
}
