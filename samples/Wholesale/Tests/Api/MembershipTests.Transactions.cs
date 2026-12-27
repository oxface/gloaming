using System.Data.Common;
using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Access.Persistence;
using Gloaming.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Tests.Api;

// Composes: ActorIdentity, Tenancy and Auditing in one transaction.
// Protects: membership administration under concurrency and faults.
public sealed partial class MembershipTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentChanges_AtTheSameRevision_AcceptOnlyOne(bool opposing)
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await PrepareMembershipsAsync(app);
        await using var connection = new NpgsqlConnection(app.Owner);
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
            await Wait.UntilBlockedAsync(
                app.Owner,
                2,
                Token,
                statement: "%access.organizations%FOR UPDATE%"
            );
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
    public async Task Administrators_SuspendingEachOtherAtOnce_LeaveOneOfThemActive()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await PrepareMembershipsAsync(app, targetAdministrator: true);
        await using var connection = new NpgsqlConnection(app.Owner);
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
            await Wait.UntilBlockedAsync(
                app.Owner,
                2,
                Token,
                statement: "%access.organizations%FOR UPDATE%"
            );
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

    // One application takes both faults in turn: each one leaves the revision that the next
    // attempt expects.
    [Fact]
    public async Task Suspension_WhenItsOwnOrItsAuditWriteFails_ChangesNothingAndCanBeRetried()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await PrepareMembershipsAsync(app);
        foreach (
            var (table, condition) in new[]
            {
                ("access.memberships", "revision < 2"),
                ("access.audit_entries", "schema_version > 1"),
            }
        )
        {
            await app.ExecuteAsync(
                $"ALTER TABLE {table} ADD CONSTRAINT injected_fault CHECK ({condition})"
            );
            await Assert.ThrowsAsync<DbUpdateException>(() => ChangeMembershipAsync(app, true, 1));
            var stored = await StoredMembershipAsync(app);
            int audits = (await MembershipAuditsAsync(app)).Length;
            Assert.True(
                (stored.Status, stored.Revision, audits) == (1, 1, 0),
                $"{table}: status {stored.Status}, revision {stored.Revision}, {audits} audits"
            );
            await app.ExecuteAsync($"ALTER TABLE {table} DROP CONSTRAINT injected_fault");
        }

        Assert.IsType<MembershipChangeResult.Changed>(await ChangeMembershipAsync(app, true, 1));
        Assert.Single(await MembershipAuditsAsync(app));
    }

    [Fact]
    public async Task MembershipChange_OutsideHttpWithoutATenantOrHumanActor_IsRejectedWithoutAudit()
    {
        await using var app = await ApiHost.StartAsync(postgres);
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
    public async Task Change_OvertakenByAWriteThatTakesNoOrganizationLock_IsAConflict()
    {
        var writer = new OutsideMembershipRevision();
        await using var app = await ApiHost.StartAsync(postgres, configureHost: builder =>
            builder.ConfigureServices(services =>
                services.AddDbContext<AccessDbContext>(options => options.AddInterceptors(writer))
            )
        );
        await PrepareMembershipsAsync(app);
        await app.ExecuteAsync(
            "INSERT INTO access.organizations (id, slug) VALUES ('foreign-proof', 'foreign-proof')"
        );
        writer.ConnectionString = app.Owner;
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
}
