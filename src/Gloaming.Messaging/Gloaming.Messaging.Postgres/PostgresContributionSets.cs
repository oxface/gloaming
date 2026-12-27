using System.Data.Common;
using Gloaming.Json;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL contribution sets in one pair of tables, on the caller's
/// transaction.</summary>
/// <remarks>
/// <see cref="ContributionSets{TStore}"/> holds the checks and decisions; this class issues the
/// PostgreSQL statements. Registration accepts any isolation; adding a contribution and timing out
/// require ReadCommitted, because they decide on what a transaction they waited for committed. The
/// object opens no connection, so it can be constructed directly or registered with
/// <see cref="PostgresContributionSetServiceCollectionExtensions.AddPostgresContributionSets{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class PostgresContributionSets<TStore> : ContributionSets<TStore>
{
    private readonly string _sets;
    private readonly string _contributions;

    /// <summary>Binds the operations to their tables without opening a connection.</summary>
    /// <param name="sets">The set table, created from
    /// <see cref="PostgresMessagingSchema.CreateContributionTablesSql"/>.</param>
    /// <param name="contributions">The contribution table, created with it.</param>
    /// <param name="outbox">The module's outbox in the same database, for the notices.</param>
    /// <param name="dueIntents">The module's due intents in the same database, for the timeout
    /// signal.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a contribution or a
    /// stored notice can have.</param>
    /// <param name="maxExpected">The most contributors a registered set can expect.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes, or both tables are
    /// the same.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> or
    /// <paramref name="maxExpected"/> is not positive.</exception>
    public PostgresContributionSets(
        StorageTable sets,
        StorageTable contributions,
        IOutbox<TStore> outbox,
        IDueIntents<TStore> dueIntents,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes,
        int maxExpected = 100
    )
        : base(outbox, dueIntents, maxPayloadBytes, maxExpected)
    {
        (_sets, _contributions) = PostgresSql.QuotePair(sets, contributions);
    }

    /// <inheritdoc />
    protected override async Task InsertSetAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        RetainedContributionSet retained,
        CancellationToken cancellationToken
    )
    {
        PostgresSql.RequireTransaction(
            transaction,
            "Contribution-set registration",
            readCommitted: false
        );

        await using var command = PostgresSql.Command(
            transaction,
            $"""
            INSERT INTO {_sets}
              (scope_key, work_id, generation_id, expected, completion, due_at, timeout_signal,
               timeout_outcome, state)
            VALUES (@scope, @work, @generation, CAST(@expected AS jsonb),
                    CAST(@completion AS jsonb), CAST(@dueAt AS timestamp with time zone),
                    CAST(@signal AS jsonb), CAST(@outcome AS jsonb), @state)
            """
        );
        KeyParameters(command, key);
        PostgresSql.Parameter(command, "expected", retained.Expected);
        PostgresSql.Parameter(command, "completion", retained.Completion);
        PostgresSql.Parameter(command, "dueAt", retained.DueAt);
        PostgresSql.Parameter(command, "signal", retained.TimeoutSignal);
        PostgresSql.Parameter(command, "outcome", retained.TimeoutOutcome);
        PostgresSql.Parameter(command, "state", (int)retained.State);
        await DriverCallCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<RetainedContributionSet?> LockSetAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        CancellationToken cancellationToken
    )
    {
        PostgresSql.RequireTransaction(
            transaction,
            "Adding a contribution or timing out a set",
            readCommitted: true
        );

        await using var command = PostgresSql.Command(
            transaction,
            $"""
            SELECT expected, completion, due_at, timeout_signal, timeout_outcome, state
            FROM {_sets}
            WHERE scope_key = @scope AND work_id = @work AND generation_id = @generation
            FOR UPDATE
            """
        );
        KeyParameters(command, key);
        var rows = await DriverRows.ReadAsync(
            command,
            reader => new RetainedContributionSet(
                reader.GetString(0),
                JsonText.Compact(reader.GetString(1)),
                PostgresSql.OptionalTime(reader, 2),
                Notice(reader, 3),
                Notice(reader, 4),
                (ContributionSetState)reader.GetInt32(5)
            ),
            cancellationToken
        );
        return rows.FirstOrDefault();
    }

    /// <inheritdoc />
    protected override async Task<RetainedContribution?> ReadContributionAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        string contributorId,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            SELECT name, schema_version, payload FROM {_contributions}
            WHERE scope_key = @scope AND work_id = @work AND generation_id = @generation
              AND contributor_id = @contributor
            """
        );
        KeyParameters(command, key);
        PostgresSql.Parameter(command, "contributor", contributorId);
        var rows = await DriverRows.ReadAsync(
            command,
            reader => new RetainedContribution(
                reader.GetString(0),
                reader.GetInt32(1),
                reader.GetString(2)
            ),
            cancellationToken
        );
        return rows.FirstOrDefault();
    }

    /// <inheritdoc />
    protected override async Task<int> CountContributionsAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            SELECT CAST(count(*) AS integer) FROM {_contributions}
            WHERE scope_key = @scope AND work_id = @work AND generation_id = @generation
            """
        );
        KeyParameters(command, key);
        return (int)
            (await DriverCallCancellation.RunAsync(command.ExecuteScalarAsync, cancellationToken))!;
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
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            INSERT INTO {_contributions}
              (scope_key, work_id, generation_id, contributor_id, name, schema_version, payload)
            VALUES (@scope, @work, @generation, @contributor, @name, @schema,
                    CAST(@payload AS jsonb))
            """
        );
        KeyParameters(command, key);
        PostgresSql.Parameter(command, "contributor", contributorId);
        PostgresSql.Parameter(command, "name", value.Name);
        PostgresSql.Parameter(command, "schema", value.SchemaVersion);
        PostgresSql.Parameter(command, "payload", value.Payload.GetRawText());
        await DriverCallCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task UpdateSetAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        ContributionSetState state,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            UPDATE {_sets} SET state = @state
            WHERE scope_key = @scope AND work_id = @work AND generation_id = @generation
            """
        );
        KeyParameters(command, key);
        PostgresSql.Parameter(command, "state", (int)state);
        await DriverCallCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }

    // jsonb renders with whitespace that would count against the outbox's budget.
    private static string? Notice(DbDataReader reader, int ordinal) =>
        PostgresSql.Text(reader, ordinal) is { } text ? JsonText.Compact(text) : null;

    private static void KeyParameters(DbCommand command, ContributionSetKey key)
    {
        PostgresSql.Parameter(command, "scope", key.ScopeKey);
        PostgresSql.Parameter(command, "work", key.WorkId);
        PostgresSql.Parameter(command, "generation", key.GenerationId);
    }
}
