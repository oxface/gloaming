using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Composes: Messaging outbox retention with the restricted dispatch login.
public sealed partial class SalesDispatchTests
{
    [Fact]
    public async Task ExistingDispatchCredentialCannotDeleteThroughTheRetentionOperation()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await SalesDispatchProof.CreateAsync(postgres, rabbit, token);
        await proof.Reservations.StartAsync(Request(), token);
        await using var services = proof.DispatchServices();
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<SalesOutboxDbContext>();
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            database.InTransactionAsync(
                transaction =>
                    PostgresOutboxRetention.DeleteCompletedBatchAsync(
                        transaction,
                        SalesDbContext.Outbox,
                        "inventory.reserve-stock",
                        new DateTimeOffset(2020, 1, 2, 0, 0, 0, TimeSpan.Zero),
                        1,
                        token
                    ),
                token
            )
        );
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        Assert.Equal(
            1,
            await proof.CountAsync(
                "SELECT count(*) FROM sales.outbox_messages WHERE attempts = 0 AND lease_token IS NULL",
                token
            )
        );
    }
}
