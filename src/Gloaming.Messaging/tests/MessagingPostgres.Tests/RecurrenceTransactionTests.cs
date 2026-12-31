using System.Data.Common;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.Messaging.Postgres.Tests;

// An EF caller's lost commit response. RecurrenceBehaviour proves rollback and savepoints,
// EfRecurrenceBehaviour a failed save, and ServerRecurrenceCompetitionBehaviour competing operations.
public sealed class RecurrenceTransactionTests(PostgreSqlFixture postgres)
    : RecurrenceProof(postgres)
{
    [Fact]
    public async Task Planning_AfterALostCommitResponse_StagesNoOccurrenceTwice()
    {
        var definition = Interval(MissedOccurrences.CatchUp(2));
        string connection = await SetupAsync(definition);
        Guid[] proposed;
        await using (var database = RecurrenceDatabase.Open(connection, new LoseResponse()))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await RecurrenceDatabase.Recurrence.PlanAsync(
                database.Transaction,
                Key,
                definition.Calendar,
                definition.Missed,
                Anchor.AddMinutes(10),
                100,
                Maintenance,
                Token
            );
            proposed = await database
                .Set<DueIntentRow>()
                .Select(row => row.MessageId)
                .Order()
                .ToArrayAsync(Token);
            await Assert.ThrowsAsync<IOException>(() => transaction.CommitAsync(Token));
        }

        // Fresh observation advances from committed progress rather than re-enqueuing either retained occurrence.
        await PlanAsync(connection, definition, Anchor.AddMinutes(10));
        await using var read = RecurrenceDatabase.Open(connection);
        Assert.Equal(3, await read.Set<DueIntentRow>().CountAsync(Token));
        Assert.Equal(
            proposed,
            await read.Set<DueIntentRow>()
                .Where(row => row.DueAt <= Anchor.AddMinutes(10))
                .Select(row => row.MessageId)
                .Order()
                .ToArrayAsync(Token)
        );
        await ExpectedAsync(
            connection,
            Anchor.AddMinutes(5),
            Anchor.AddMinutes(10),
            Anchor.AddMinutes(15)
        );
    }

    private sealed class LoseResponse : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) => throw new IOException("Native commit completed; acknowledgement was lost.");
    }
}
