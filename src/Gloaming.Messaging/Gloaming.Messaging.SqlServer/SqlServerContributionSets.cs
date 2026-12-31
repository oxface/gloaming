using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Json;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

/// <summary>SQL Server contribution sets in one pair of tables, on the caller's
/// transaction.</summary>
/// <remarks>
/// <see cref="ContributionSets{TStore}"/> holds the checks and decisions; this class issues the
/// SQL Server statements. Registration accepts any isolation; adding a contribution and timing out
/// require ReadCommitted, because they decide on what a transaction they waited for committed. The
/// object opens no connection, so it can be constructed directly or registered with
/// <see cref="SqlServerContributionSetServiceCollectionExtensions.AddSqlServerContributionSets{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class SqlServerContributionSets<TStore> : ContributionSets<TStore>
{
    private const string Identity =
        "scope_key = @scope AND work_id = @work AND generation_id = @generation";

    private readonly string _sets;
    private readonly string _contributions;

    /// <summary>Binds the operations to their tables without opening a connection.</summary>
    /// <param name="sets">The set table, created from
    /// <see cref="SqlServerMessagingSchema.CreateContributionTablesSql"/>.</param>
    /// <param name="contributions">The contribution table, created with it.</param>
    /// <param name="outbox">The module's outbox in the same database, for the notices.</param>
    /// <param name="dueIntents">The module's due intents in the same database, for the timeout
    /// signal.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a contribution or a
    /// stored notice can have.</param>
    /// <param name="maxExpected">The most contributors a registered set can expect.</param>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units, or both tables are
    /// the same.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> or
    /// <paramref name="maxExpected"/> is not positive.</exception>
    public SqlServerContributionSets(
        StorageTable sets,
        StorageTable contributions,
        IOutbox<TStore> outbox,
        IDueIntents<TStore> dueIntents,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes,
        int maxExpected = 100
    )
        : base(outbox, dueIntents, maxPayloadBytes, maxExpected)
    {
        (_sets, _contributions) = SqlServerSql.QuotePair(sets, contributions);
    }

    /// <inheritdoc />
    protected override async Task InsertSetAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        RetainedContributionSet retained,
        CancellationToken cancellationToken
    )
    {
        DriverTransaction.RequireOpen(transaction, "Contribution-set registration");

        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            INSERT INTO {_sets}
              (scope_key, work_id, generation_id, expected, completion, due_at, timeout_signal,
               timeout_outcome, state)
            VALUES (@scope, @work, @generation, @expected, @completion,
                    CAST(@dueAt AS datetimeoffset(7)), @signal, @outcome, @state)
            """
        );
        KeyParameters(command, key);
        SqlServerSql.Parameter(command, "expected", retained.Expected);
        SqlServerSql.Parameter(command, "completion", retained.Completion);
        SqlServerSql.Parameter(command, "dueAt", retained.DueAt);
        SqlServerSql.Parameter(command, "signal", retained.TimeoutSignal);
        SqlServerSql.Parameter(command, "outcome", retained.TimeoutOutcome);
        SqlServerSql.Parameter(command, "state", (int)retained.State);
        await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<RetainedContributionSet?> LockSetAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        CancellationToken cancellationToken
    )
    {
        DriverTransaction.RequireReadCommitted(
            transaction,
            "Adding a contribution or timing out a set"
        );

        // UPDLOCK waits for a holder, also under READ_COMMITTED_SNAPSHOT, and then reads the row it
        // committed. It waits for the row of an uncommitted registration too.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            SELECT expected, completion, due_at, timeout_signal, timeout_outcome, state
            FROM {_sets} WITH (UPDLOCK, ROWLOCK)
            WHERE {Identity}
            """
        );
        KeyParameters(command, key);
        var rows = await DriverRows.ReadAsync(
            command,
            reader => new RetainedContributionSet(
                reader.GetString(0),
                reader.GetString(1),
                SqlServerSql.OptionalTime(reader, 2),
                SqlServerSql.Text(reader, 3),
                SqlServerSql.Text(reader, 4),
                (ContributionSetState)reader.GetInt32(5)
            ),
            cancellationToken
        );
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <inheritdoc />
    protected override async Task<RetainedContribution?> ReadContributionAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        string contributorId,
        CancellationToken cancellationToken
    )
    {
        // Without READ_COMMITTED_SNAPSHOT a plain read waits for each uncommitted row that it passes.
        // The seek passes only this set's, which the lock on the set keeps free.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            SELECT name, schema_version, payload FROM {_contributions} WITH (FORCESEEK)
            WHERE {Identity} AND contributor_id = @contributor
            """
        );
        KeyParameters(command, key);
        SqlServerSql.Parameter(command, "contributor", contributorId);
        var rows = await DriverRows.ReadAsync(
            command,
            reader => new RetainedContribution(
                reader.GetString(0),
                reader.GetInt32(1),
                reader.GetString(2)
            ),
            cancellationToken
        );
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <inheritdoc />
    protected override async Task<int> CountContributionsAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        CancellationToken cancellationToken
    )
    {
        // A seek for the same reason as in ReadContributionAsync.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            SELECT COUNT(*) FROM {_contributions} WITH (FORCESEEK)
            WHERE {Identity}
            """
        );
        KeyParameters(command, key);
        return (int)(await DriverCallCancellation.ExecuteScalarAsync(command, cancellationToken))!;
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
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            INSERT INTO {_contributions}
              (scope_key, work_id, generation_id, contributor_id, name, schema_version, payload)
            VALUES (@scope, @work, @generation, @contributor, @name, @schema, @payload)
            """
        );
        KeyParameters(command, key);
        SqlServerSql.Parameter(command, "contributor", contributorId);
        SqlServerSql.Parameter(command, "name", value.Name);
        SqlServerSql.Parameter(command, "schema", value.SchemaVersion);
        SqlServerSql.Parameter(command, "payload", SqlServerSql.Payload(value.Payload));
        await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task UpdateSetAsync(
        DbTransaction transaction,
        ContributionSetKey key,
        ContributionSetState state,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            {SqlServerSql.DeclareNow}
            UPDATE {_sets} SET state = @state, closed_at = {SqlServerSql.Now}
            WHERE {Identity}
            """
        );
        KeyParameters(command, key);
        SqlServerSql.Parameter(command, "state", (int)state);
        await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
    }

    private static void KeyParameters(DbCommand command, ContributionSetKey key)
    {
        SqlServerSql.Parameter(command, "scope", key.ScopeKey);
        SqlServerSql.Parameter(command, "work", key.WorkId);
        SqlServerSql.Parameter(command, "generation", key.GenerationId);
    }
}
