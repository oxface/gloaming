using System.Data.Common;

namespace Gloaming.Messaging.Sqlite.Tests;

// The two due-intent operations recurrence calls, over a table of this suite: the SQLite package
// does not implement IDueIntents.
internal sealed class TestDueIntents<TStore> : IDueIntents<TStore>
{
    public const string Table = "\"due_intents\"";

    public const string Ddl = $"""
        CREATE TABLE {Table} (
            scope_key TEXT NOT NULL,
            schedule_id TEXT NOT NULL,
            occurrence_id TEXT NOT NULL,
            due_at INTEGER NOT NULL,
            message_id TEXT NOT NULL UNIQUE,
            state INTEGER NOT NULL,
            PRIMARY KEY (scope_key, schedule_id, occurrence_id)
        ) STRICT;
        """;

    public async Task StageAsync(
        DbTransaction transaction,
        DueIntentKey key,
        DateTimeOffset dueAt,
        OutgoingMessage message,
        CancellationToken cancellationToken
    )
    {
        await using var command = Command(
            transaction,
            $"INSERT INTO {Table} VALUES (@scope, @schedule, @occurrence, @due, @message, 1)",
            ("scope", key.ScopeKey),
            ("schedule", key.ScheduleId.ToString("D")),
            ("occurrence", key.OccurrenceId.ToString("D")),
            ("due", dueAt.ToUnixTimeMilliseconds()),
            ("message", message.MessageId.ToString("D"))
        );
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<DueIntentBatchSuppression> SuppressPendingAsync(
        DbTransaction transaction,
        string scopeKey,
        Guid scheduleId,
        int maximum,
        CancellationToken cancellationToken
    )
    {
        const string Pending = "scope_key = @scope AND schedule_id = @schedule AND state = 1";
        (string, object)[] parameters =
        [
            ("scope", scopeKey),
            ("schedule", scheduleId.ToString("D")),
            ("maximum", maximum),
        ];
        await using var update = Command(
            transaction,
            $"""
            UPDATE {Table} SET state = 2 WHERE rowid IN
              (SELECT rowid FROM {Table} WHERE {Pending} ORDER BY due_at LIMIT @maximum)
            """,
            parameters
        );
        int suppressed = await update.ExecuteNonQueryAsync(cancellationToken);
        await using var remaining = Command(
            transaction,
            $"SELECT EXISTS (SELECT 1 FROM {Table} WHERE {Pending})",
            parameters
        );
        return new(suppressed, (long)(await remaining.ExecuteScalarAsync(cancellationToken))! == 1);
    }

    public Task<DueIntentSuppression> SuppressAsync(
        DbTransaction transaction,
        DueIntentKey key,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException();

    public Task<IReadOnlyList<Guid>> ReleaseAsync(
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset cutoff,
        int maximum,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException();

    private static DbCommand Command(
        DbTransaction transaction,
        string sql,
        params ReadOnlySpan<(string Name, object Value)> parameters
    )
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        return command;
    }
}
