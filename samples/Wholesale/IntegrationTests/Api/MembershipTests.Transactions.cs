using System.Data.Common;
using Gloaming.ActorIdentity;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Access.Persistence;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

// Composes: ActorIdentity, Tenancy and Auditing in one transaction.
// Protects: membership administration under concurrency and faults.
public sealed partial class CompositionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentIdenticalOrOpposingIntentsCannotOverwriteAnAcceptedRevision(
        bool opposing
    )
    {
        await using var app = await StartAsync();
        await PrepareMembershipsAsync(app);
        await using var connection = new NpgsqlConnection(Owner(app));
        await connection.OpenAsync(Token);
        await using var barrier = await connection.BeginTransactionAsync(Token);
        await using (
            var command = new NpgsqlCommand(
                "SELECT id FROM access.organizations WHERE id = 'wholesale-alpha' FOR UPDATE",
                connection,
                barrier
            )
        )
            await command.ExecuteScalarAsync(Token);
        Task<MembershipChangeResult> first = ChangeMembershipAsync(app, true, 1);
        Task<MembershipChangeResult> second = ChangeMembershipAsync(app, !opposing, 1);
        try
        {
            await WaitForMembershipLocksAsync(app, 2);
        }
        finally
        {
            await barrier.RollbackAsync(CancellationToken.None);
        }

        var outcomes = await Task.WhenAll(first, second);
        Assert.Single(outcomes.OfType<MembershipChangeResult.Changed>());
        Assert.All(outcomes, outcome =>
            Assert.True(
                outcome is MembershipChangeResult.Changed or MembershipChangeResult.Conflict
                    || (opposing && outcome is MembershipChangeResult.AlreadyInRequestedState)
            )
        );
        Assert.Equal(2, (await StoredMembershipAsync(app)).Status);
        Assert.Equal(2, (await StoredMembershipAsync(app)).Revision);
        Assert.Single(await MembershipAuditsAsync(app));
    }

    [Fact]
    public async Task ConcurrentAdministratorsCannotSuspendEachOtherAndLeaveNoActiveAdministrator()
    {
        await using var app = await StartAsync();
        await PrepareMembershipsAsync(app, targetAdministrator: true);
        await using var connection = new NpgsqlConnection(Owner(app));
        await connection.OpenAsync(Token);
        await using var barrier = await connection.BeginTransactionAsync(Token);
        await using (
            var command = new NpgsqlCommand(
                "SELECT id FROM access.organizations WHERE id = 'wholesale-alpha' FOR UPDATE",
                connection,
                barrier
            )
        )
            await command.ExecuteScalarAsync(Token);
        var first = ChangeMembershipAsync(app, true, 1);
        var second = ChangeMembershipAsync(
            app,
            true,
            1,
            AdministratorMembership,
            "application-alpha"
        );
        try
        {
            await WaitForMembershipLocksAsync(app, 2);
        }
        finally
        {
            await barrier.RollbackAsync(CancellationToken.None);
        }
        var outcomes = await Task.WhenAll(first, second);
        Assert.Single(outcomes.OfType<MembershipChangeResult.Changed>());
        Assert.Single(outcomes.OfType<MembershipChangeResult.NotFound>());
        var memberships = new[]
        {
            await StoredMembershipAsync(app),
            await StoredMembershipAsync(app, AdministratorMembership),
        };
        Assert.Single(memberships, row => row.Status == 1 && row.CanAdminister);
        Assert.Single(await MembershipAuditsAsync(app));
    }

    [Fact]
    public async Task FailureOfAnyTransactionalParticipantLeavesNeitherTransitionNorAcceptedAudit()
    {
        await using var app = await StartAsync();
        await PrepareMembershipsAsync(app);
        await ExecuteAsync(
            app,
            "ALTER TABLE access.audit_entries ADD CONSTRAINT proof_membership_audit CHECK (schema_version > 1)"
        );
        await Assert.ThrowsAsync<DbUpdateException>(() => ChangeMembershipAsync(app, true, 1));
        Assert.Equal(1, (await StoredMembershipAsync(app)).Status);
        Assert.Equal(1, (await StoredMembershipAsync(app)).Revision);
        Assert.Empty(await MembershipAuditsAsync(app));
        await ExecuteAsync(
            app,
            "ALTER TABLE access.audit_entries DROP CONSTRAINT proof_membership_audit"
        );
        Assert.IsType<MembershipChangeResult.Changed>(await ChangeMembershipAsync(app, true, 1));
        Assert.Single(await MembershipAuditsAsync(app));
    }

    [Fact]
    public async Task DirectAdministrationRequiresExplicitSelectedTenantAndHumanActor()
    {
        await using var app = await StartAsync();
        await PrepareMembershipsAsync(app);
        var organization = TenantContext.ForTenant(new TenantId("wholesale-alpha"));
        var administrator = Actor.Human(new ActorId(Administrator));
        foreach (
            var (tenant, actor) in new (TenantContext?, Actor?)[]
            {
                (null, administrator),
                (TenantContext.Tenantless(), administrator),
                (organization, null),
                (organization, Actor.Anonymous),
                (organization, Actor.System(new ActorId("worker"))),
            }
        )
        {
            await using var scope = app.Services.CreateAsyncScope();
            if (tenant is not null)
                scope
                    .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
                    .Initialize(tenant);
            if (actor is not null)
                scope
                    .ServiceProvider.GetRequiredService<IActorContextInitializer>()
                    .Initialize(new ActorContext(actor));
            var failure = await Record.ExceptionAsync(() =>
                scope
                    .ServiceProvider.GetRequiredService<IMembershipAdministration>()
                    .SuspendAsync(new(TargetMembership, 1), Token)
            );
            Assert.True(
                failure is InvalidOperationException,
                $"Tenant '{tenant}', actor '{actor}': {failure}"
            );
        }

        Assert.Empty(await MembershipAuditsAsync(app));
    }

    [Fact]
    public async Task UncoordinatedTargetWriteStillLosesThroughNativeRevisionOrOrganizationPredicate()
    {
        var writer = new OutsideMembershipRevision();
        await using var app = await StartAsync(configureHost: builder =>
            builder.Services.AddDbContext<AccessDbContext>(options =>
                options.AddInterceptors(writer)
            )
        );
        await PrepareMembershipsAsync(app);
        await ExecuteAsync(
            app,
            "INSERT INTO access.organizations (id, slug) VALUES ('foreign-proof', 'foreign-proof')"
        );
        writer.ConnectionString = Owner(app);
        writer.Assignment = "revision = revision + 1";
        Assert.IsType<MembershipChangeResult.Conflict>(await ChangeMembershipAsync(app, true, 1));
        Assert.Null(writer.Assignment);
        Assert.Equal(2, (await StoredMembershipAsync(app)).Revision);
        writer.Assignment = "organization_id = 'foreign-proof'";
        Assert.IsType<MembershipChangeResult.Conflict>(await ChangeMembershipAsync(app, true, 2));
        Assert.Null(writer.Assignment);
        Assert.IsType<MembershipChangeResult.NotFound>(await ChangeMembershipAsync(app, true, 2));
        var persisted = await StoredMembershipAsync(app);
        Assert.Equal(1, persisted.Status);
        Assert.Equal(2, persisted.Revision);
        Assert.Empty(await MembershipAuditsAsync(app));
    }

    private sealed class OutsideMembershipRevision : DbCommandInterceptor
    {
        public string ConnectionString { get; set; } = "";
        public string? Assignment { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                Assignment is { } assignment
                && command.CommandText.Contains(
                    "UPDATE access.memberships",
                    StringComparison.Ordinal
                )
            )
            {
                Assignment = null;
                await using var connection = new NpgsqlConnection(ConnectionString);
                await connection.OpenAsync(cancellationToken);
                await using var competing = new NpgsqlCommand(
                    $"UPDATE access.memberships SET {assignment} WHERE id = 'a1100000-0000-0000-0000-000000000001'",
                    connection
                );
                await competing.ExecuteNonQueryAsync(cancellationToken);
            }
            return result;
        }
    }

    private static async Task WaitForMembershipLocksAsync(WebApplication app, int count)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await using var observer = new NpgsqlConnection(Owner(app));
        await observer.OpenAsync(deadline.Token);
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*) FROM pg_stat_activity WHERE datname = current_database()
              AND pid <> pg_backend_pid() AND state = 'active' AND wait_event_type = 'Lock'
              AND query LIKE '%access.organizations%' AND query LIKE '%FOR UPDATE%'
            """,
            observer
        );
        while (
            Convert.ToInt64(
                await command.ExecuteScalarAsync(deadline.Token),
                System.Globalization.CultureInfo.InvariantCulture
            ) < count
        )
            await Task.Delay(25, deadline.Token);
    }
}
