using System.Net;
using System.Net.Http.Json;
using Gloaming.ActorIdentity;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Access.Persistence;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Api.Endpoints;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Tests.Api;

// Composes: ActorIdentity, Tenancy and Auditing.
// Protects: membership administration.
public sealed partial class MembershipTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly Guid TargetMembership = Guid.Parse(
        "a1100000-0000-0000-0000-000000000001"
    );
    private static readonly Guid AdministratorMembership = Guid.Parse(
        "a1100000-0000-0000-0000-000000000002"
    );
    private const string Administrator = "membership-administrator";
    internal const string AdministratorIssuer = "https://membership-administrator.test";
    private const string OrdinaryIssuer = "https://ordinary-member.test";

    [Fact]
    public async Task Suspension_ByAnAdministrator_ClosesOnlyThatOrganizationsProtectedRoutesUntilReactivated()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await PrepareMembershipsAsync(app, targetAdministrator: true);
        using var client = app.SecureClient();
        var profile = await ProfileTests.ReadProfileAsync(app, client);
        var other = await ProfileTests.ReadProfileAsync(
            app,
            client,
            SalesDemoSeed.BetaCustomerId,
            "south-supply"
        );
        var targetSession = await app.IssueTokenAsync(client);
        var administrator = await app.IssueTokenAsync(client, AdministratorIssuer);

        using (var request = MembershipRequest(administrator, suspend: true, revision: 1))
        using (var response = await client.SendAsync(request, Token))
        {
            response.EnsureSuccessStatusCode();
            var changed = await response.Content.ReadFromJsonAsync<OrganizationMembership>(Token);
            Assert.Equal(MembershipStatus.Suspended, changed!.Status);
            Assert.Equal(2, changed.Revision);
            Assert.True(changed.CanAdministerMemberships);
        }

        using (var read = new HttpRequestMessage(HttpMethod.Get, ProfileTests.ProfilePath()))
        {
            read.Headers.Add("Cookie", targetSession.AuthenticationCookie);
            using var denied = await client.SendAsync(read, Token);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }

        using (var mutation = ProfileTests.EditRequest(targetSession))
        using (var denied = await client.SendAsync(mutation, Token))
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        using (var identity = new HttpRequestMessage(HttpMethod.Get, "/identity"))
        {
            identity.Headers.Add("Cookie", targetSession.AuthenticationCookie);
            using var response = await client.SendAsync(identity, Token);
            response.EnsureSuccessStatusCode();
            Assert.Equal(
                "application-alpha",
                (await response.Content.ReadFromJsonAsync<IdentityResponse>(Token))!.ActorId
            );
        }

        using (
            var otherRead = new HttpRequestMessage(
                HttpMethod.Get,
                ProfileTests.ProfilePath(other.CustomerId, "south-supply")
            )
        )
        {
            otherRead.Headers.Add("Cookie", targetSession.AuthenticationCookie);
            using var response = await client.SendAsync(otherRead, Token);
            response.EnsureSuccessStatusCode();
        }

        using (
            var otherEdit = ProfileTests.EditRequest(
                targetSession,
                new ProfileEdit(other.AddressId, 1, "Other Organization", "Other street"),
                ProfileTests.ProfilePath(other.CustomerId, "south-supply")
            )
        )
        using (var response = await client.SendAsync(otherEdit, Token))
            response.EnsureSuccessStatusCode();

        // Public Organization routes deliberately remain public after protected admission closes.
        using (
            var catalog = app.Request(
                "/organizations/north-supply/catalog",
                "https://identity.test"
            )
        )
        using (var response = await client.SendAsync(catalog, Token))
            response.EnsureSuccessStatusCode();

        await using (var inspect = AdministrationScope(app))
        {
            await using var sales = app.OwnerSales();
            var persisted = await ApiHost.InSalesTransactionAsync(inspect, () =>
                inspect
                    .ServiceProvider.GetRequiredService<Gloaming.Samples.Wholesale.Sales.Contracts.ICustomerProfiles>()
                    .ReadAsync(profile.CustomerId, Token)
            );
            Assert.Equal(profile, persisted);
            Assert.Empty(await sales.Set<AuditRecord>().AsNoTracking().ToArrayAsync(Token));
            // The one audit row is the other Organization's profile edit.
            Assert.Equal(
                1,
                await sales
                    .Set<AuditRecord>()
                    .IgnoreQueryFilters()
                    .CountAsync(row => row.TenantKey == "wholesale-beta", Token)
            );
            Assert.Empty(await sales.OutboxRows().ToArrayAsync(Token));
        }

        using (var request = MembershipRequest(administrator, suspend: false, revision: 2))
        using (var response = await client.SendAsync(request, Token))
            response.EnsureSuccessStatusCode();

        Assert.Equal(profile, await ProfileTests.ReadProfileAsync(app, client));
        // Retained administration authority is eligible again, checked from persisted state.
        using (var selfRead = app.Request(MembershipPath(), "https://identity.test"))
        using (var response = await client.SendAsync(selfRead, Token))
            response.EnsureSuccessStatusCode();

        var state = await StoredMembershipAsync(app);
        Assert.Equal("application-alpha", state.UserId);
        Assert.Equal(1, state.Status);
        Assert.Equal(3, state.Revision);
        var audits = await MembershipAuditsAsync(app);
        Assert.Equal(2, audits.Length);
        Assert.All(audits, entry =>
        {
            Assert.Equal(ActorKind.Human, entry.ActorKind);
            Assert.Equal(Administrator, entry.ActorKey);
            Assert.Equal("wholesale-alpha", entry.TenantKey);
            Assert.Equal("access", entry.Source);
            Assert.Equal("membership", entry.SubjectType);
            Assert.Equal(TargetMembership.ToString("D"), entry.SubjectKey);
            Assert.Equal("accepted", entry.Outcome);
            Assert.Null(entry.InitiatorKey);
            Assert.Equal("application-alpha", entry.Details.GetProperty("UserId").GetString());
            Assert.Equal(5, entry.Details.EnumerateObject().Count());
        });
        Assert.Contains(audits, entry =>
            entry.Action == "membership.suspended"
            && entry.Details.GetProperty("PreviousRevision").GetInt64() == 1
            && entry.Details.GetProperty("Revision").GetInt64() == 2
        );
        Assert.Contains(audits, entry =>
            entry.Action == "membership.reactivated"
            && entry.Details.GetProperty("PreviousStatus").GetInt32() == 2
            && entry.Details.GetProperty("Status").GetInt32() == 1
        );
    }

    [Fact]
    public async Task Change_RepeatedOrStale_AddsNoTransitionOrAuditRecord()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await PrepareMembershipsAsync(app);
        Assert.IsType<MembershipChangeResult.Changed>(await ChangeMembershipAsync(app, true, 1));
        Assert.IsType<MembershipChangeResult.Conflict>(await ChangeMembershipAsync(app, true, 1));
        Assert.IsType<MembershipChangeResult.AlreadyInRequestedState>(
            await ChangeMembershipAsync(app, true, 2)
        );
        Assert.Single(await MembershipAuditsAsync(app));
        Assert.IsType<MembershipChangeResult.Changed>(await ChangeMembershipAsync(app, false, 2));
        Assert.IsType<MembershipChangeResult.Conflict>(await ChangeMembershipAsync(app, true, 1));
        Assert.IsType<MembershipChangeResult.Conflict>(await ChangeMembershipAsync(app, false, 2));
        Assert.IsType<MembershipChangeResult.AlreadyInRequestedState>(
            await ChangeMembershipAsync(app, false, 3)
        );
        Assert.Equal(3, (await StoredMembershipAsync(app)).Revision);
        Assert.Equal(2, (await MembershipAuditsAsync(app)).Length);

        // A new/repeated request reauthorizes even when its target is already in that state.
        await app.ExecuteAsync(
            "UPDATE access.memberships SET can_administer_memberships = false WHERE user_id = 'membership-administrator'"
        );
        Assert.IsType<MembershipChangeResult.NotFound>(await ChangeMembershipAsync(app, false, 3));
        Assert.Equal(2, (await MembershipAuditsAsync(app)).Length);
    }

    [Fact]
    public async Task SelfSuspension_ByAnAdministrator_IsRejectedAndLeavesNoAuditRecord()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await PrepareMembershipsAsync(app);
        Assert.IsType<MembershipChangeResult.LastAdministrator>(
            await ChangeMembershipAsync(app, true, 1, AdministratorMembership)
        );
        await app.ExecuteAsync(
            "UPDATE access.memberships SET can_administer_memberships = true WHERE user_id = 'application-alpha' AND organization_id = 'wholesale-alpha'"
        );
        Assert.IsType<MembershipChangeResult.SelfSuspensionNotAllowed>(
            await ChangeMembershipAsync(app, true, 1, AdministratorMembership)
        );
        Assert.Empty(await MembershipAuditsAsync(app));
        Assert.Equal(1, (await StoredMembershipAsync(app, AdministratorMembership)).Status);
    }

    [Fact]
    public async Task Reactivation_AfterAdminRightsWereRevokedWhileSuspended_DoesNotRestoreThem()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await PrepareMembershipsAsync(app, targetAdministrator: true);
        Assert.IsType<MembershipChangeResult.Changed>(await ChangeMembershipAsync(app, true, 1));
        await app.ExecuteAsync(
            "UPDATE access.memberships SET can_administer_memberships = false WHERE user_id = 'application-alpha' AND organization_id = 'wholesale-alpha'"
        );
        Assert.IsType<MembershipChangeResult.Changed>(await ChangeMembershipAsync(app, false, 2));
        Assert.False((await StoredMembershipAsync(app)).CanAdminister);
        await using var scope = AdministrationScope(app, "application-alpha");
        Assert.Null(
            await scope
                .ServiceProvider.GetRequiredService<IMembershipAdministration>()
                .ReadAsync(TargetMembership, Token)
        );
    }

    [Fact]
    public async Task AdminRequest_ByAnOrdinaryMemberOrForAForeignOrUnknownTarget_IsNotFound()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await PrepareMembershipsAsync(app);
        using var client = app.SecureClient();
        foreach (
            var (issuer, target) in new[]
            {
                (OrdinaryIssuer, TargetMembership),
                (
                    AdministratorIssuer,
                    await MembershipIdAsync(app, "application-alpha", "wholesale-beta")
                ),
                (AdministratorIssuer, Guid.NewGuid()),
            }
        )
        {
            var session = await app.IssueTokenAsync(client, issuer);
            using var request = MembershipRequest(session, true, 1, target);
            using var response = await client.SendAsync(request, Token);
            Assert.Equal(
                (issuer, target, HttpStatusCode.NotFound),
                (issuer, target, response.StatusCode)
            );
            using var read = app.Request(MembershipPath(target), issuer);
            using var readResponse = await client.SendAsync(read, Token);
            Assert.Equal(
                (issuer, target, HttpStatusCode.NotFound),
                (issuer, target, readResponse.StatusCode)
            );
        }

        Assert.Equal(1, (await StoredMembershipAsync(app)).Status);
        Assert.Empty(await MembershipAuditsAsync(app));
    }

    [Fact]
    public async Task AdminRequest_WithoutAntiforgeryASignInOrValidInput_ChangesNothing()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await PrepareMembershipsAsync(app);
        using var client = app.SecureClient();
        var session = await app.IssueTokenAsync(client, AdministratorIssuer);
        foreach (
            var (revision, target, omitted, status) in new (long, Guid, string?, HttpStatusCode)[]
            {
                (1, TargetMembership, "X-CSRF-TOKEN", HttpStatusCode.BadRequest),
                (1, TargetMembership, "Cookie", HttpStatusCode.Unauthorized),
                (0, TargetMembership, null, HttpStatusCode.BadRequest),
                (long.MaxValue, TargetMembership, null, HttpStatusCode.BadRequest),
                (1, Guid.Empty, null, HttpStatusCode.BadRequest),
            }
        )
        {
            using var request = MembershipRequest(session, true, revision, target);
            if (omitted is not null)
                request.Headers.Remove(omitted);
            using var response = await client.SendAsync(request, Token);
            Assert.Equal(
                (revision, target, omitted, status),
                (revision, target, omitted, response.StatusCode)
            );
        }

        Assert.Equal(1, (await StoredMembershipAsync(app)).Revision);
        Assert.Empty(await MembershipAuditsAsync(app));
    }

    internal static async Task PrepareMembershipsAsync(
        ApiHost app,
        bool targetAdministrator = false
    )
    {
        await app.ExecuteAsync(
            """
            UPDATE access.memberships SET id = 'a1100000-0000-0000-0000-000000000001',
                can_administer_memberships = @target_admin
            WHERE organization_id = 'wholesale-alpha' AND user_id = 'application-alpha';
            INSERT INTO access.users (id) VALUES ('membership-administrator'), ('ordinary-member');
            INSERT INTO access.external_identities (issuer, subject, user_id) VALUES
                ('https://membership-administrator.test', 'shared-subject', 'membership-administrator'),
                ('https://ordinary-member.test', 'shared-subject', 'ordinary-member');
            INSERT INTO access.memberships (id, organization_id, user_id, status, can_administer_memberships) VALUES
                ('a1100000-0000-0000-0000-000000000002', 'wholesale-alpha', 'membership-administrator', 1, true),
                ('a1100000-0000-0000-0000-000000000003', 'wholesale-alpha', 'ordinary-member', 1, false);
            """,
            new NpgsqlParameter("target_admin", targetAdministrator)
        );
    }

    private static string MembershipPath(Guid? id = null) =>
        $"/organizations/north-supply/memberships/{id ?? TargetMembership}";

    internal static HttpRequestMessage MembershipRequest(
        ProtectedSession session,
        bool suspend,
        long revision,
        Guid? id = null
    ) =>
        session.Request(
            HttpMethod.Post,
            MembershipPath(id) + (suspend ? "/suspend" : "/reactivate"),
            new MembershipEdit(revision)
        );

    internal static AsyncServiceScope AdministrationScope(
        ApiHost app,
        string user = Administrator,
        string organization = "wholesale-alpha"
    )
    {
        var scope = app.Services.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<IActorContextInitializer>()
            .Initialize(new ActorContext(Actor.Human(new ActorId(user))));
        scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId(organization)));
        return scope;
    }

    internal static async Task<MembershipChangeResult> ChangeMembershipAsync(
        ApiHost app,
        bool suspend,
        long revision,
        Guid? target = null,
        string user = Administrator
    )
    {
        await using var scope = AdministrationScope(app, user);
        var commands = scope.ServiceProvider.GetRequiredService<IMembershipAdministration>();
        var change = new MembershipChange(target ?? TargetMembership, revision);
        return suspend
            ? await commands.SuspendAsync(change, Token)
            : await commands.ReactivateAsync(change, Token);
    }

    private static async Task<MembershipSnapshot> StoredMembershipAsync(
        ApiHost app,
        Guid? target = null
    )
    {
        await using var scope = app.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        Guid id = target ?? TargetMembership;
        return await database
            .Database.SqlQuery<MembershipSnapshot>(
                $"""
                SELECT id AS "Id", user_id AS "UserId", status AS "Status", revision AS "Revision",
                    can_administer_memberships AS "CanAdminister" FROM access.memberships WHERE id = {id}
                """
            )
            .SingleAsync(Token);
    }

    private static async Task<Guid> MembershipIdAsync(ApiHost app, string user, string organization)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<AccessDbContext>()
            .Database.SqlQuery<Guid>(
                $"""
                SELECT id AS "Value" FROM access.memberships WHERE user_id = {user} AND organization_id = {organization} AND status IN (1,2)
                """
            )
            .SingleAsync(Token);
    }

    private static async Task<AuditRecord[]> MembershipAuditsAsync(ApiHost app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<AccessDbContext>()
            .Set<AuditRecord>()
            .AsNoTracking()
            .OrderBy(row => row.OccurredAt)
            .ThenBy(row => row.Id)
            .ToArrayAsync(Token);
    }

    private sealed record MembershipSnapshot(
        Guid Id,
        string UserId,
        int Status,
        long Revision,
        bool CanAdminister
    );
}
