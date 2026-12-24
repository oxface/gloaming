using System.Net;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Samples.Wholesale.Tests.Api;

// Protects: the sample's Conflict results. A serialization failure or deadlock during a
// membership, profile or draft edit is a fault (500), not a stale revision (409).
public sealed class DatabaseFaultTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("access.memberships", "40001")]
    [InlineData("access.memberships", "40P01")]
    [InlineData("access.memberships", "23514")]
    [InlineData("sales.customer_addresses", "40001")]
    [InlineData("sales.customer_addresses", "40P01")]
    [InlineData("sales.customer_addresses", "23514")]
    [InlineData("sales.draft_orders", "40001")]
    [InlineData("sales.draft_orders", "40P01")]
    [InlineData("sales.draft_orders", "23514")]
    public async Task VersionedEdit_FailingOnADatabaseError_IsAServerErrorNotAConflict(
        string table,
        string state
    )
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await MembershipTests.PrepareMembershipsAsync(app);
        using var client = app.SecureClient();
        var administrator = await app.IssueTokenAsync(client, MembershipTests.AdministratorIssuer);
        var editor = await app.IssueTokenAsync(client);
        HttpRequestMessage Edit() =>
            table switch
            {
                "access.memberships" => MembershipTests.MembershipRequest(
                    administrator,
                    suspend: true,
                    revision: 1
                ),
                "sales.customer_addresses" => ProfileTests.EditRequest(editor),
                _ => DraftOrderTests.DraftEditRequest(editor),
            };

        // The trigger raises the state on the edit's UPDATE without any competing writer.
        await app.ExecuteAsync(
            $"""
            CREATE FUNCTION public.fail_update() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'injected' USING ERRCODE = '{state}'; END; $$;
            CREATE TRIGGER fail_update BEFORE UPDATE ON {table}
            FOR EACH ROW EXECUTE FUNCTION public.fail_update();
            """
        );
        using var first = Edit();
        using var faulted = await client.SendAsync(first, Token);
        Assert.Equal(HttpStatusCode.InternalServerError, faulted.StatusCode);

        // The fault rolled back, so the same revision still commits; replaying it is then stale.
        await app.ExecuteAsync($"DROP TRIGGER fail_update ON {table}");
        using var next = Edit();
        using var recovered = await client.SendAsync(next, Token);
        recovered.EnsureSuccessStatusCode();
        using var replay = Edit();
        using var stale = await client.SendAsync(replay, Token);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }
}
