using System.Net;
using System.Net.Http.Json;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Tests.Api;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Samples.Wholesale.Tests.Journeys;

// Composes: the Api on its restricted logins, ActorIdentity, Tenancy and Auditing.
// Protects: an administrator can close and reopen a member's access to the Organization.
public sealed class AccessTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task Membership_SuspendedAndReactivated_ClosesAndRestoresAccess()
    {
        var token = TestContext.Current.CancellationToken;
        await using var app = await ApiHost.StartAsync(postgres);
        await MembershipTests.PrepareMembershipsAsync(app);
        using var client = app.SecureClient();
        var administrator = await app.IssueTokenAsync(client, MembershipTests.AdministratorIssuer);

        // The member reads the Organization's drafts.
        Assert.Equal(HttpStatusCode.OK, await ReadAsMemberAsync());

        // Suspension closes the Organization to the member, who keeps the same sign-in.
        var suspended = await ChangeAsync(suspend: true, revision: 1);
        Assert.Equal(MembershipStatus.Suspended, suspended.Status);
        Assert.Equal(HttpStatusCode.NotFound, await ReadAsMemberAsync());

        // Reactivation opens it again.
        var active = await ChangeAsync(suspend: false, suspended.Revision);
        Assert.Equal(MembershipStatus.Active, active.Status);
        Assert.Equal(HttpStatusCode.OK, await ReadAsMemberAsync());

        // Each change left one audit record.
        const string audits = "SELECT count(*) FROM access.audit_entries";
        Assert.Equal(2, await Sql.CountAsync(app.Owner, audits, token));

        async Task<HttpStatusCode> ReadAsMemberAsync()
        {
            string drafts = OrderLifecycleTests.DraftCollection();
            using var request = app.Request(drafts, "https://identity.test");
            using var response = await client.SendAsync(request, token);
            return response.StatusCode;
        }

        async Task<OrganizationMembership> ChangeAsync(bool suspend, long revision)
        {
            using var request = MembershipTests.MembershipRequest(administrator, suspend, revision);
            using var response = await client.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<OrganizationMembership>(token))!;
        }
    }
}
