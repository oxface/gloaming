using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

// Rows staged by IOutbox.Enqueue participate in their native transaction (ADR 0047 step 7): staging
// and saves need the active connected transaction that enqueued them, and while it is current, a
// row EF already reports as saved must match its stored key and generated columns.
[Collection("Messaging PostgreSQL")]
public sealed class EnqueueParticipationTests(PostgreSqlFixture postgres)
{
    private const string StoredMismatch =
        "An unchanged outbox participant must already match stored values in the original transaction.";
    private const string OriginalTransaction =
        "Save outgoing work in the native transaction that enqueued it.";
    private const string EnqueueTransaction =
        "Enqueue requires the caller's explicit native EF transaction.";
    private const string ProducerPassword = "producer-proof";

    public static TheoryData<string, bool> LostInserts =>
        new()
        {
            { "premature-acceptance", false },
            { "premature-acceptance", true },
            { "savepoint-rollback", false },
            { "savepoint-rollback", true },
            { "same-key-committed-elsewhere", false },
            { "same-key-committed-elsewhere", true },
            { "savepoint-rollback-then-same-key-committed", false },
            { "savepoint-rollback-then-same-key-committed", true },
        };

    public static TheoryData<string, string, bool> Ended()
    {
        TheoryData<string, string, bool> cases = [];
        foreach (string ending in new[] { "close", "commit", "rollback", "dispose" })
        {
            cases.Add(ending, "enqueue", false);
            foreach (string stage in new[] { "added", "unchanged" })
            {
                cases.Add(ending, stage, false);
                cases.Add(ending, stage, true);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(LostInserts))]
    public async Task AnEnqueuedRowWhoseInsertIsNotStoredRejectsALaterSave(
        string fault,
        bool asynchronous
    )
    {
        string connection = await DatabaseAsync(postgres);
        // A row another transaction committed has the same key but its own generated values.
        var committed =
            fault == "same-key-committed-elsewhere" ? await EnqueueAsync(connection) : null;
        var message = Message(committed?.MessageId);
        await using (var writer = Context(connection))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(Token);
            new EfOutbox<OutboxConsumer>(writer).Enqueue(message);
            if (fault.StartsWith("savepoint-rollback", StringComparison.Ordinal))
            {
                await transaction.CreateSavepointAsync("enqueue", Token);
                await SaveAsync(writer, asynchronous);
                await transaction.RollbackToSavepointAsync("enqueue", Token);
            }
            else
                writer.ChangeTracker.AcceptAllChanges();

            // The tracked row holds the values its undone insert returned.
            if (fault == "savepoint-rollback-then-same-key-committed")
                committed = await EnqueueAsync(connection, message);

            Assert.Equal(
                EntityState.Unchanged,
                writer.ChangeTracker.Entries<OutboxMessageRecord>().Single().State
            );
            writer.Add(Business());
            Assert.Equal(StoredMismatch, await RejectedAsync(writer, asynchronous));
            await transaction.RollbackAsync(Token);
        }

        await using var fresh = Context(connection);
        Assert.Empty(await fresh.Set<BusinessState>().ToArrayAsync(Token));
        Assert.Equal(
            committed is null ? 0 : 1,
            await fresh.Set<OutboxMessageRecord>().CountAsync(Token)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARestrictedProducerVerifiesItsSavedRowThroughTheKeyAndGeneratedColumns(
        bool asynchronous
    )
    {
        string connection = await DatabaseAsync(postgres);
        string restricted = await ProducerAsync(connection);
        await using (var writer = Context(restricted))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(Token);
            new EfOutbox<OutboxConsumer>(writer).Enqueue(Message());
            await SaveAsync(writer, asynchronous);
            writer.Add(Business());
            await SaveAsync(writer, asynchronous);
            await transaction.CommitAsync(Token);
        }

        await using (var fresh = Context(connection))
        {
            Assert.Single(await fresh.Set<BusinessState>().ToArrayAsync(Token));
            Assert.Single(await fresh.Set<OutboxMessageRecord>().ToArrayAsync(Token));
        }

        // The read finds the row by message_id, so a producer that saves again needs SELECT on it.
        await SqlAsync(
            connection,
            $"REVOKE SELECT (message_id) ON messages.pending FROM \"{Role(restricted)}\""
        );
        await using (var writer = Context(restricted))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(Token);
            new EfOutbox<OutboxConsumer>(writer).Enqueue(Message());
            await SaveAsync(writer, asynchronous);
            writer.Add(Business());
            var denied = await Assert.ThrowsAsync<PostgresException>(() =>
                SaveAsync(writer, asynchronous)
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            await transaction.RollbackAsync(Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALaterTransactionNeitherReadsNorRejectsARowAnEndedTransactionSaved(
        bool asynchronous
    )
    {
        string connection = await DatabaseAsync(postgres);
        await using var writer = Context(connection);
        await using (var original = await writer.Database.BeginTransactionAsync(Token))
        {
            new EfOutbox<OutboxConsumer>(writer).Enqueue(Message());
            await SaveAsync(writer, asynchronous);
            await original.CommitAsync(Token);
        }

        // After commit the dispatcher may advance the stored lifecycle the insert returned.
        await SqlAsync(
            connection,
            "UPDATE messages.pending SET revision = revision + 1, available_at = clock_timestamp()"
        );
        await using var later = await writer.Database.BeginTransactionAsync(Token);
        writer.Add(Business());
        await SaveAsync(writer, asynchronous);
        await later.CommitAsync(Token);
        Assert.Equal(
            EntityState.Unchanged,
            writer.ChangeTracker.Entries<OutboxMessageRecord>().Single().State
        );
        await using var fresh = Context(connection);
        Assert.Single(await fresh.Set<BusinessState>().ToArrayAsync(Token));
    }

    [Theory]
    [MemberData(nameof(Ended))]
    public async Task StagingAndSavesRequireAnActiveTransaction(
        string ending,
        string stage,
        bool asynchronous
    )
    {
        string connection = await DatabaseAsync(postgres);
        await using var writer = Context(connection);
        await using var transaction = await writer.Database.BeginTransactionAsync(Token);
        var outbox = new EfOutbox<OutboxConsumer>(writer);
        if (stage != "enqueue")
            outbox.Enqueue(Message());
        if (stage == "unchanged")
            await SaveAsync(writer, asynchronous);

        // EF keeps the wrapper current while the native transaction ends underneath it.
        var native = transaction.GetDbTransaction();
        switch (ending)
        {
            case "close":
                await writer.Database.GetDbConnection().CloseAsync();
                break;
            case "commit":
                await native.CommitAsync(Token);
                break;
            case "rollback":
                await native.RollbackAsync(Token);
                break;
            default:
                await native.DisposeAsync();
                break;
        }

        Assert.Same(transaction, writer.Database.CurrentTransaction);

        if (stage == "enqueue")
            Assert.Equal(
                EnqueueTransaction,
                Assert.Throws<InvalidOperationException>(() => outbox.Enqueue(Message())).Message
            );
        else
        {
            writer.Add(Business());
            Assert.Equal(OriginalTransaction, await RejectedAsync(writer, asynchronous));
        }
    }

    private static BusinessState Business() =>
        new()
        {
            Id = Guid.NewGuid(),
            Amount = 1,
            Version = 1,
        };

    private static async Task SaveAsync(DbContext database, bool asynchronous)
    {
        if (asynchronous)
            await database.SaveChangesAsync(Token);
        else
            database.SaveChanges();
    }

    private static async Task<string> RejectedAsync(DbContext database, bool asynchronous) =>
        (
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SaveAsync(database, asynchronous)
            )
        ).Message;

    // INSERT, plus SELECT on the key and the six generated columns: no payload SELECT.
    private static async Task<string> ProducerAsync(string connection)
    {
        string role = "producer_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD '{ProducerPassword}' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA messages TO "{role}";
            GRANT INSERT ON messages.business, messages.pending TO "{role}";
            GRANT SELECT (message_id, queued_at, available_at, revision, failure_count,
                failures_since_redrive, redrive_count) ON messages.pending TO "{role}";
            """
        );
        return new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = ProducerPassword,
        }.ConnectionString;
    }

    private static string Role(string connection) =>
        new NpgsqlConnectionStringBuilder(connection).Username!;
}
