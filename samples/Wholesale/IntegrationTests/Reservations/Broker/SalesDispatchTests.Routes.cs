namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Composes: Messaging outbox route selection with the Sales outbox the Worker shares.
// Protects: the restricted broker Worker claims reservation work, not an unselected route.
public sealed partial class SalesDispatchTests
{
    // The unselected row is older than the reservation command, so a dispatcher registered
    // without its route keys claims it first.
    [Fact(Timeout = 60_000)]
    public async Task RestrictedBrokerExecutableLeavesUnselectedRouteUnclaimedWhileStockPublicationProgresses()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await SalesDispatchProof.CreateAsync(postgres, rabbit, token);
        await proof.SqlAsync(
            """
            INSERT INTO sales.outbox_messages (message_id, route_key, message_name, schema_version, payload, tenant_key, attempts)
            VALUES (gen_random_uuid(), 'unselected.destination', 'unselected.message', 1, '{}', 'wholesale-alpha', 0)
            """,
            token
        );
        await proof.Reservations.StartAsync(Request(), token);
        await using var worker = proof.StartWorker();
        await WorkflowProof.EventuallyAsync(
            async () =>
                await proof.CountAsync(
                    "SELECT count(*) FROM sales.outbox_messages WHERE route_key = 'inventory.reserve-stock' AND dispatched_at IS NOT NULL",
                    token
                ) == 1,
            token
        );
        await worker.StopAsync(token);
        Assert.Equal(
            1,
            await proof.CountAsync(
                "SELECT count(*) FROM sales.outbox_messages WHERE route_key = 'unselected.destination' AND attempts = 0 AND revision = 0 AND lease_token IS NULL AND lease_until IS NULL AND dispatched_at IS NULL",
                token
            )
        );
    }
}
