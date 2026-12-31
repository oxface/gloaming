using System.Data.Common;
using Gloaming.Json;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The SQL Server part of a recurrence harness: the tables beside SqlServerBilling's outbox and the
// stores bound to them. Each table's name contains "]", which quoting must double.
public static class SqlServerScheduling
{
    public static StorageTable DueIntents { get; } = new("billing", "due]intents");
    public static StorageTable Generations { get; } = new("billing", "recurring]intents");

    // A fresh database with these tables.
    internal static async Task<Harness<TStore>> CreateAsync<TStore>(
        SqlServerFixture sqlServer,
        bool readCommittedSnapshot = true
    )
    {
        var harness = new Harness<TStore>(
            await SqlServerBilling.SqlClientAsync<TStore>(
                sqlServer,
                readCommittedSnapshot,
                TestContext.Current.CancellationToken
            )
        );
        await harness.ExecuteAsync(SqlServerMessagingSchema.CreateDueIntentTableSql(DueIntents));
        await harness.ExecuteAsync(
            SqlServerMessagingSchema.CreateRecurringIntentTableSql(Generations)
        );
        return harness;
    }

    public sealed class Harness<TStore>(SqlClientHarness<TStore> storage)
        : RecurrenceHarness<TStore>(storage)
    {
        public SqlClientHarness<TStore> Server { get; } = storage;

        public override string DueIntentTable => "billing.[due]]intents]";
        public override string GenerationTable => "billing.[recurring]]intents]";
        public override string JsonCheck => "ck_recurring)intents_json";

        public override IRecurringIntents<TStore> Recurrence { get; } =
            new SqlServerRecurringIntents<TStore>(
                Generations,
                new SqlServerDueIntents<TStore>(
                    SqlServerScheduling.DueIntents,
                    SqlServerBilling.Outbox
                )
            );

        public override IDueIntents<TStore> DueIntents(
            int maxPayloadBytes = JsonAdmission.DefaultMaxBytes
        ) =>
            new SqlServerDueIntents<TStore>(
                SqlServerScheduling.DueIntents,
                SqlServerBilling.Outbox,
                maxPayloadBytes
            );

        public override async Task WaitUntilBlockedAsync(Task competitor)
        {
            await Server.WaitForBlockedSessionAsync();
            Assert.False(competitor.IsCompleted);
        }

        // The same for one of several competitors, by its transaction.
        public Task WaitUntilBlockedAsync(StorageTransaction competitor) =>
            Server.WaitForBlockedSessionAsync(
                ((SqlConnection)competitor.Transaction.Connection!).ServerProcessId
            );

        public override Task<int> DeleteClosedAsync(
            DbTransaction transaction,
            string scopeKey,
            DateTimeOffset closedBefore,
            int batchSize,
            CancellationToken? token = null
        ) =>
            SqlServerDueIntentRetention.DeleteClosedBatchAsync(
                transaction,
                SqlServerScheduling.DueIntents,
                scopeKey,
                closedBefore,
                batchSize,
                token ?? TestContext.Current.CancellationToken
            );

        // A transaction in which a lock wait fails by itself (error 1222), so that a slow run is not
        // taken for a blocked one.
        public async Task<StorageTransaction> BeginBoundedAsync()
        {
            var transaction = await Storage.BeginAsync();
            await ExecuteAsync("SET LOCK_TIMEOUT 5000", transaction);
            return transaction;
        }

        public async Task ExecuteAsync(string sql, StorageTransaction transaction)
        {
            await using var command = transaction.Transaction.Connection!.CreateCommand();
            command.Transaction = transaction.Transaction;
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        // A shared lock on one occurrence's entry in one index, and on nothing else, until the
        // transaction ends: it selects only what every index has.
        public Task HoldAsync(StorageTransaction reader, string index, string occurrence) =>
            ExecuteAsync(
                $"""
                DECLARE @id uniqueidentifier;
                SELECT @id = occurrence_id FROM {DueIntentTable} WITH (REPEATABLEREAD, ROWLOCK, FORCESEEK, INDEX({index}))
                WHERE {occurrence}
                """,
                reader
            );

        // Every row or index entry of the due-intent table that the transaction has locked, by index,
        // and nothing above it but the intent to lock rows.
        public async Task AssertLocksAsync(
            StorageTransaction transaction,
            params (string Index, int Keys)[] expected
        )
        {
            await using var command = transaction.Transaction.Connection!.CreateCommand();
            command.Transaction = transaction.Transaction;
            command.CommandText = $"""
                SELECT locks.resource_type, COALESCE(indexes.name, N''), COUNT(*)
                FROM sys.dm_tran_locks AS locks
                LEFT JOIN sys.partitions AS part ON part.hobt_id = locks.resource_associated_entity_id
                LEFT JOIN sys.indexes AS indexes ON indexes.object_id = part.object_id AND indexes.index_id = part.index_id
                WHERE locks.request_session_id = @@SPID AND locks.request_mode NOT IN ('IS', 'IX', 'IU')
                    AND (part.object_id = OBJECT_ID('{DueIntentTable}')
                        OR (locks.resource_type = 'OBJECT' AND locks.resource_associated_entity_id = OBJECT_ID('{DueIntentTable}')))
                GROUP BY locks.resource_type, indexes.name
                """;
            List<string> held = [];
            await using var reader = await command.ExecuteReaderAsync(
                TestContext.Current.CancellationToken
            );
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
                held.Add($"{reader.GetString(0)} {reader.GetString(1)} {reader.GetInt32(2)}");

            Assert.Equal(
                expected.Select(keys => $"KEY {keys.Index} {keys.Keys}").Order(),
                held.Order()
            );
        }
    }
}
