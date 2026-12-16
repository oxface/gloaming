using System.Net;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

// Protects: the sample's Conflict results. A serialization failure or deadlock during a
// membership, profile or draft edit is a fault (500), not a stale revision (409).
public sealed partial class CompositionTests
{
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
    public async Task DatabaseFaultsDuringAVersionedEditAreNotConflicts(string table, string state)
    {
        await using var app = await StartAsync();
        await PrepareMembershipsAsync(app);
        using var client = SecureClient(app);
        var administrator = await IssueTokenAsync(app, client, AdministratorIssuer);
        var editor = await IssueTokenAsync(app, client);
        HttpRequestMessage Edit() =>
            table switch
            {
                "access.memberships" => MembershipRequest(
                    administrator,
                    suspend: true,
                    revision: 1
                ),
                "sales.customer_addresses" => EditRequest(editor),
                _ => DraftEditRequest(editor),
            };

        // The trigger raises the state on the edit's UPDATE without any competing writer.
        await ExecuteAsync(
            app,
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
        await ExecuteAsync(app, $"DROP TRIGGER fail_update ON {table}");
        using var next = Edit();
        using var recovered = await client.SendAsync(next, Token);
        recovered.EnsureSuccessStatusCode();
        using var replay = Edit();
        using var stale = await client.SendAsync(replay, Token);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }
}
