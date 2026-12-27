using System.Data.Common;
using Gloaming.Json;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite contribution sets in one pair of tables, on the caller's transaction.</summary>
/// <remarks>
/// <see cref="ContributionSets{TStore}"/> holds the checks and decisions; this class issues the
/// SQLite statements. Every operation takes the database write lock before it reads, so a competing
/// call waits up to the connection's default timeout and then fails with SQLITE_BUSY. The object
/// opens no connection, so it can be constructed directly or registered with
/// <see cref="SqliteContributionSetServiceCollectionExtensions.AddSqliteContributionSets{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class SqliteContributionSets<TStore> : ContributionSets<TStore>
{
    private const string Identity =
        "scope_key = @scope AND work_id = @work AND generation_id = @generation";

    private readonly string _sets;
    private readonly string _contributions;

    /// <summary>Binds the operations to their tables without opening a connection.</summary>
    /// <param name="sets">The set table, created from
    /// <see cref="SqliteMessagingSchema.CreateContributionTablesSql"/>.</param>
    /// <param name="contributions">The contribution table, created with it in the same
    /// schema.</param>
    /// <param name="outbox">The module's outbox in the same database, for the notices.</param>
    /// <param name="dueIntents">The module's due intents in the same database, for the timeout
    /// signal.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a contribution or a
    /// stored notice can have.</param>
    /// <param name="maxExpected">The most contributors a registered set can expect.</param>
    /// <exception cref="ArgumentException">Both tables are the same, or their schemas
    /// differ.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> or
    /// <paramref name="maxExpected"/> is not positive.</exception>
    public SqliteContributionSets(
        StorageTable sets,
        StorageTable contributions,
        IOutbox<TStore> outbox,
        IDueIntents<TStore> dueIntents,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes,
        int maxExpected = 100
    )
        : base(outbox, dueIntents, maxPayloadBytes, maxExpected)
    {
        (_sets, _contributions) = SqliteSql.QuotePair(sets, contributions);
    }

    /// <inheritdoc />
    protected override async Task InsertSetAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        RetainedContributionSet retained,
        CancellationToken cancellationToken
    )
    {
        SqliteSql.RequireTransaction(transaction, "Contribution-set registration");

        await using var command = SqliteSql.Command(
            transaction,
            $"""
            INSERT INTO {_sets}
              (scope_key, work_id, generation_id, expected, completion, due_at, timeout_signal,
               timeout_outcome, state)
            VALUES (@scope, @work, @generation, @expected, @completion, @dueAt, @signal, @outcome,
                    @state)
            """
        );
        KeyParameters(command, key);
        SqliteSql.Parameter(command, "expected", retained.Expected);
        SqliteSql.Parameter(command, "completion", retained.Completion);
        SqliteSql.Parameter(
            command,
            "dueAt",
            retained.DueAt is { } dueAt ? SqliteSql.Microseconds(dueAt) : null
        );
        SqliteSql.Parameter(command, "signal", retained.TimeoutSignal);
        SqliteSql.Parameter(command, "outcome", retained.TimeoutOutcome);
        SqliteSql.Parameter(command, "state", (int)retained.State);
        await DatabaseCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<RetainedContributionSet?> LockSetAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        CancellationToken cancellationToken
    )
    {
        SqliteSql.RequireTransaction(transaction, "Adding a contribution or timing out a set");

        await SqliteSql.TakeWriteLockAsync(transaction, _sets, "state", cancellationToken);
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            SELECT expected, completion, due_at, timeout_signal, timeout_outcome, state
            FROM {_sets} WHERE {Identity}
            """
        );
        KeyParameters(command, key);
        await using var reader = await DatabaseCancellation.RunAsync(
            command.ExecuteReaderAsync,
            cancellationToken
        );
        if (!await DatabaseCancellation.RunAsync(reader.ReadAsync, cancellationToken))
            return null;

        return new(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : SqliteSql.FromMicroseconds(reader.GetInt64(2)),
            SqliteSql.Text(reader, 3),
            SqliteSql.Text(reader, 4),
            (ContributionSetState)reader.GetInt32(5)
        );
    }

    /// <inheritdoc />
    protected override async Task<RetainedContribution?> ReadContributionAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        string contributorId,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            SELECT name, schema_version, payload FROM {_contributions}
            WHERE {Identity} AND contributor_id = @contributor
            """
        );
        KeyParameters(command, key);
        SqliteSql.Parameter(command, "contributor", contributorId);
        await using var reader = await DatabaseCancellation.RunAsync(
            command.ExecuteReaderAsync,
            cancellationToken
        );
        return await DatabaseCancellation.RunAsync(reader.ReadAsync, cancellationToken)
            ? new(reader.GetString(0), reader.GetInt32(1), reader.GetString(2))
            : null;
    }

    /// <inheritdoc />
    protected override async Task<int> CountContributionsAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteSql.Command(
            transaction,
            $"SELECT count(*) FROM {_contributions} WHERE {Identity}"
        );
        KeyParameters(command, key);
        return checked(
            (int)
                (long)
                    (
                        await DatabaseCancellation.RunAsync(
                            command.ExecuteScalarAsync,
                            cancellationToken
                        )
                    )!
        );
    }

    /// <inheritdoc />
    protected override async Task InsertContributionAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        string contributorId,
        ContributionValue value,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            INSERT INTO {_contributions}
              (scope_key, work_id, generation_id, contributor_id, name, schema_version, payload)
            VALUES (@scope, @work, @generation, @contributor, @name, @schema, json(@payload))
            """
        );
        KeyParameters(command, key);
        SqliteSql.Parameter(command, "contributor", contributorId);
        SqliteSql.Parameter(command, "name", value.Name);
        SqliteSql.Parameter(command, "schema", value.SchemaVersion);
        SqliteSql.Parameter(command, "payload", value.Payload.GetRawText());
        await DatabaseCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task UpdateSetAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        ContributionSetState state,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteSql.Command(
            transaction,
            $"UPDATE {_sets} SET state = @state WHERE {Identity}"
        );
        KeyParameters(command, key);
        SqliteSql.Parameter(command, "state", (int)state);
        await DatabaseCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }

    private static void KeyParameters(DbCommand command, ContributionSetKey key)
    {
        SqliteSql.Parameter(command, "scope", key.ScopeKey);
        SqliteSql.Parameter(command, "work", key.WorkId);
        SqliteSql.Parameter(command, "generation", key.GenerationId);
    }
}
