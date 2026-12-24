using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.Postgres.Tests;

// The delivery's transaction ended underneath EF, which keeps it as the context's current one.
// Npgsql also keeps its connection, unlike the other drivers.
public sealed class EfInboxHandlerTransactionTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Delivery_WhoseTransactionEndedUnderneathEf_IsRejectedBeforeTheHandlerRuns()
    {
        await using var database = await OpenAsync(new SaveCount());
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var handler = new RecordingHandler(database, endTransaction: false);
        await transaction.GetDbTransaction().CommitAsync(Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.HandleAsync(Delivery(transaction), Token)
        );

        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Handler_ThatEndsTheTransactionUnderneathEf_IsRejectedBeforeTheSave()
    {
        var saves = new SaveCount();
        await using var database = await OpenAsync(saves);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var handler = new RecordingHandler(database, endTransaction: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.HandleAsync(Delivery(transaction), Token)
        );

        Assert.Equal(1, handler.Calls);
        Assert.Equal(0, saves.Started);
    }

    private static InboxDelivery Delivery(IDbContextTransaction transaction) =>
        new(
            new IncomingMessage(
                Guid.NewGuid(),
                "orders",
                "orders.placed",
                1,
                JsonSerializer.SerializeToElement(new { amount = 7 })
            ),
            transaction.GetDbTransaction()
        );

    private async Task<DbContext> OpenAsync(SaveCount saves) =>
        new(
            new DbContextOptionsBuilder()
                .UseNpgsql(await postgres.CreateDatabaseAsync(Token))
                .AddInterceptors(saves)
                .Options
        );

    private sealed class RecordingHandler(DbContext database, bool endTransaction)
        : EfInboxHandler<DbContext>(database)
    {
        public int Calls { get; private set; }

        protected override async Task HandleAsync(
            IncomingMessage message,
            DbTransaction transaction,
            CancellationToken cancellationToken
        )
        {
            Calls++;
            if (endTransaction)
                await transaction.CommitAsync(cancellationToken);
        }
    }

    private sealed class SaveCount : SaveChangesInterceptor
    {
        public int Started { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Started++;
            return ValueTask.FromResult(result);
        }
    }
}
