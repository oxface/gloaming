using System.Data;
using System.Data.Common;
using Gloaming.Messaging.StorageAuthoring;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Claims messages from one SQL Server outbox, calls the publisher after the claim
/// commits and commits the outcomes.</summary>
/// <remarks>
/// <see cref="OutboxDispatcher{TStore}"/> holds the dispatch sequence; this class issues its SQL
/// Server statements, each step in a ReadCommitted transaction. Construct it directly or register
/// it with
/// <see cref="SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxDispatcher{TStore, TPublisher}"/>.
/// <para>
/// Before each of its transactions it asks the server whether one is open on the connection, and
/// refuses it with <see cref="InvalidOperationException"/>. That includes a transaction begun as SQL
/// text or under <c>IMPLICIT_TRANSACTIONS</c>, which SqlClient does not refuse.
/// </para>
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class SqlServerOutboxDispatcher<TStore> : OutboxDispatcher<TStore>
{
    // What a claim binds beside its routes: the lease token and the three parts of the lease, and the
    // twelve columns that the claim of one message returns. The claim of a batch returns rows.
    private const int ClaimParameters = 4 + 12;

    // A claim binds each route key as a parameter of its own.
    internal const int MaxRoutes = SqlServerSql.MaxParameters - ClaimParameters;

    private readonly string[]? _routeKeys;
    private readonly string _table;

    /// <summary>Binds dispatch to one outbox table and publisher without opening a connection.</summary>
    /// <param name="table">The outbox table, created from
    /// <see cref="SqlServerMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="publisher">The consumer's publisher, which interprets route keys and defines
    /// transport acceptance.</param>
    /// <param name="options">The lease, the default retry delay and the routes to claim.</param>
    /// <param name="failurePolicy">The consumer's policy for publication failures, or null to retry
    /// after <see cref="OutboxDispatchOptions.RetryDelay"/> indefinitely.</param>
    /// <param name="logger">Records each failure returned as a result, while its activity is
    /// current, or null. A thrown failure is left to the caller to log.</param>
    /// <param name="timeProvider">Times the publication deadline; the system provider when null.</param>
    /// <exception cref="ArgumentException">A table name is longer than 128 characters, or the options
    /// name more than 2,082 routes.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or is longer than
    /// <see cref="MessagingStorageRules.MaxLeaseDuration"/>, or the retry delay is
    /// negative.</exception>
    public SqlServerOutboxDispatcher(
        StorageTable table,
        IMessagePublisher publisher,
        OutboxDispatchOptions options,
        IOutboxFailurePolicy<TStore>? failurePolicy = null,
        ILogger? logger = null,
        TimeProvider? timeProvider = null
    )
        : base(publisher, options, failurePolicy, logger, timeProvider)
    {
        AdmitRoutes(options);

        _routeKeys = Options.Routes is OutboxRoutes.Only only ? [.. only.RouteKeys] : null;
        _table = SqlServerSql.Quote(table);
    }

    // Without this check, SQL Server would refuse each claim, and a worker would repeat it for ever.
    internal static void AdmitRoutes(OutboxDispatchOptions options)
    {
        if (options.Routes is OutboxRoutes.Only { RouteKeys.Count: > MaxRoutes and int count })
            throw new ArgumentException(
                $"The options name {count} routes, and a SQL Server dispatcher takes at most {MaxRoutes}: a claim binds each as a parameter, and SQL Server limits the parameters of one request.",
                nameof(options)
            );
    }

    /// <inheritdoc />
    protected override async ValueTask<DbTransaction> BeginTransactionAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        await SqlServerSql.RequireNoTransactionAsync(connection, cancellationToken);

        return await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
    }

    /// <inheritdoc />
    protected override async Task<RetainedOutgoing?> ClaimAsync(
        DbTransaction transaction,
        Guid leaseToken,
        CancellationToken cancellationToken
    )
    {
        // The row leaves through output parameters. SQL Server refuses OUTPUT beside an enabled
        // UPDATE trigger, and a result set could be a trigger's. The second statement reads the row
        // by the new token, so a claim whose lease a trigger suppressed or undid returns no row. A lock
        // wait that times out (error 1222) ends the UPDATE and not the command, and the second
        // statement could wait as long again, so the command returns there. The error still reaches
        // the caller. No other number is tested: a trigger can set @@ERROR without raising an error.
        await using var command = SqlServerSql.Command(transaction, "");
        command.CommandText = $"""
            {SqlServerSql.DeclareNow}
            WITH candidate AS (
                {Candidates(command, leaseToken, 1, "claimed.*")}
            )
            UPDATE candidate
            SET @messageId = message_id, {Lease(command)};
            IF @@ERROR = 1222 RETURN;
            SELECT @routeKey = route_key, @messageName = message_name, @schemaVersion = schema_version,
                   @payload = payload, @tenantKey = tenant_key, @correlationId = correlation_id,
                   @causationId = causation_id, @traceParent = trace_parent, @traceState = trace_state,
                   @failureCount = failure_count, @failuresSinceRedrive = failures_since_redrive
            FROM {_table}
            WHERE message_id = @messageId AND lease_token = @token;
            """;
        var messageId = SqlServerSql.Output(command, "messageId", DbType.Guid);
        var routeKey = SqlServerSql.Output(command, "routeKey", DbType.String);
        var messageName = SqlServerSql.Output(command, "messageName", DbType.String);
        var schemaVersion = SqlServerSql.Output(command, "schemaVersion", DbType.Int32);
        var payload = SqlServerSql.Output(command, "payload", DbType.String);
        var tenantKey = SqlServerSql.Output(command, "tenantKey", DbType.String);
        var correlationId = SqlServerSql.Output(command, "correlationId", DbType.String);
        var causationId = SqlServerSql.Output(command, "causationId", DbType.String);
        var traceParent = SqlServerSql.Output(command, "traceParent", DbType.String);
        var traceState = SqlServerSql.Output(command, "traceState", DbType.String);
        var failureCount = SqlServerSql.Output(command, "failureCount", DbType.Int64);
        var failuresSinceRedrive = SqlServerSql.Output(
            command,
            "failuresSinceRedrive",
            DbType.Int64
        );

        await DriverCallCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);

        return routeKey.Value is string claimedRoute
            ? new RetainedOutgoing(
                (Guid)messageId.Value!,
                claimedRoute,
                (string)messageName.Value!,
                (int)schemaVersion.Value!,
                (string)payload.Value!,
                tenantKey.Value as string,
                correlationId.Value as string,
                causationId.Value as string,
                traceParent.Value as string,
                traceState.Value as string,
                (long)failureCount.Value!,
                (long)failuresSinceRedrive.Value!
            )
            : null;
    }

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<RetainedOutgoing>> ClaimBatchAsync(
        DbTransaction transaction,
        Guid leaseToken,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        // The INSERT locks the messages, and the UPDATE leases those. In one statement SQL Server
        // would have to store the rows between reading and changing them, and for a batch about as
        // large as the backlog it does that with a sort above the locking read. Such a claim locks
        // every eligible message, and the other workers find none. The command returns when the
        // INSERT's lock wait times out, as the claim of one does at its UPDATE.
        //
        // The last statement reads the table again, by the new token, so a row whose lease a trigger
        // suppressed or undid is not returned. FORCESEEK keeps that read to the claimed rows. A scan
        // would wait for the rows of other open claims, and two claims could wait for each other.
        await using var command = SqlServerSql.Command(transaction, "");
        command.CommandText = $"""
            {SqlServerSql.DeclareNow}
            DECLARE @claimed TABLE (message_id uniqueidentifier NOT NULL PRIMARY KEY);
            INSERT INTO @claimed (message_id)
            {Candidates(command, leaseToken, batchSize, "claimed.message_id")};
            IF @@ERROR = 1222 RETURN;
            UPDATE leased
            SET {Lease(command)}
            FROM @claimed AS claimed
            JOIN {_table} AS leased WITH (ROWLOCK, FORCESEEK) ON leased.message_id = claimed.message_id;
            SELECT leased.message_id AS {OwnResultSet.Marker}, leased.route_key, leased.message_name,
                   leased.schema_version, leased.payload, leased.tenant_key, leased.correlation_id,
                   leased.causation_id, leased.trace_parent, leased.trace_state, leased.failure_count,
                   leased.failures_since_redrive
            FROM @claimed AS claimed
            JOIN {_table} AS leased WITH (ROWLOCK, FORCESEEK) ON leased.message_id = claimed.message_id
            WHERE leased.lease_token = @token
            ORDER BY leased.available_at, leased.queued_at, leased.message_id;
            """;

        var rows = await OwnResultSet.ReadAsync(command, cancellationToken);
        return
        [
            .. rows.Select(row => new RetainedOutgoing(
                (Guid)row[0],
                (string)row[1],
                (string)row[2],
                (int)row[3],
                (string)row[4],
                row[5] as string,
                row[6] as string,
                row[7] as string,
                row[8] as string,
                row[9] as string,
                (long)row[10],
                (long)row[11]
            )),
        ];
    }

    // Binds the lease and returns the assignments that give a row to the claim.
    private string Lease(DbCommand command)
    {
        string until = SqlServerSql.Later(
            command,
            "lease",
            SqlServerSql.Now,
            Options.LeaseDuration
        );
        return $"lease_token = @token, lease_until = {until}, attempts = attempts + 1, revision = revision + 1";
    }

    // Binds the lease token and the routes, and returns the SELECT that locks the first eligible
    // messages in claim order. The count goes into the text as a number, which DispatchBatchAsync has
    // admitted.
    private string Candidates(DbCommand command, Guid leaseToken, int count, string columns)
    {
        // In place of FOR UPDATE SKIP LOCKED. When the plan filters or sorts above the read,
        // UPDLOCK keeps every row it reads, and the other workers find no work. So "pending" lists
        // the eligible rows in claim order without keeping locks, and "claimed" locks each by its
        // key, or skips a locked one, and checks it again: another claim may have committed since,
        // and this one would take the same message under a live lease. The inner TOP admits every
        // row and is there because SQL Server moves no condition across a TOP, so none is left to
        // test after the lock. READCOMMITTEDLOCK lets READPAST skip locked rows with
        // READ_COMMITTED_SNAPSHOT on too, and FORCESEEK keeps a plan from scanning the table. One
        // clock read gives eligibility and the new lease one instant.
        //
        // "claimed" tests the token, so a claim repeated with one token never takes its own row again.
        // The pending index doesn't hold the token, so a test in "pending" would look up each entry.
        SqlServerSql.Parameter(command, "token", leaseToken);
        string routes = "";
        if (_routeKeys is not null)
        {
            for (int index = 0; index < _routeKeys.Length; index++)
                SqlServerSql.Parameter(command, "route" + index, _routeKeys[index]);

            routes =
                "AND route_key IN ("
                + string.Join(", ", _routeKeys.Select((_, index) => "@route" + index))
                + ")";
        }

        return $"""
            SELECT TOP ({count}) {columns}
            FROM (
                SELECT TOP ({long.MaxValue}) message_id, available_at, queued_at
                FROM {_table} WITH (READCOMMITTEDLOCK, READPAST, ROWLOCK, FORCESEEK)
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND available_at <= {SqlServerSql.Now}
                  AND (lease_until IS NULL OR lease_until <= {SqlServerSql.Now})
                  {routes}
                ORDER BY available_at, queued_at, message_id
            ) AS pending
            JOIN {_table} AS claimed WITH (UPDLOCK, READPAST, ROWLOCK, FORCESEEK(1(message_id)))
                ON claimed.message_id = pending.message_id
            WHERE claimed.dispatched_at IS NULL AND claimed.dead_lettered_at IS NULL
              AND claimed.available_at <= {SqlServerSql.Now}
              AND (claimed.lease_until IS NULL OR claimed.lease_until <= {SqlServerSql.Now})
              AND (claimed.lease_token IS NULL OR claimed.lease_token <> @token)
            ORDER BY pending.available_at, pending.queued_at, pending.message_id
            """;
    }

    /// <inheritdoc />
    protected override async Task<bool> CompleteAsync(
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken
    )
    {
        // The token is the fence: every claim writes a fresh one, so it still matches only if no
        // successor has claimed the row, whether or not the lease has expired. A token is set only
        // on an undispatched, non-dead-lettered row (the recovery-state check). An UPDATE reads its
        // target rows under update locks even with READ_COMMITTED_SNAPSHOT on, so waiting on a
        // successor's uncommitted claim evaluates the predicate on the row it commits.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            {SqlServerSql.DeclareNow}
            UPDATE {_table}
            SET dispatched_at = {SqlServerSql.Now}, lease_token = NULL, lease_until = NULL,
                revision = revision + 1
            WHERE message_id = @id AND lease_token = @token
            """
        );
        SqlServerSql.Parameter(command, "id", messageId);
        SqlServerSql.Parameter(command, "token", leaseToken);
        return await SqlServerSql.ExecuteCountAsync(command, CancellationToken.None) == 1;
    }

    /// <inheritdoc />
    protected override async Task<IReadOnlySet<Guid>> CompleteBatchAsync(
        DbTransaction transaction,
        IReadOnlyList<Guid> messageIds,
        Guid leaseToken
    )
    {
        // The server runs the UPDATE of CompleteAsync for one message after another. One UPDATE
        // joined to all the IDs could deadlock with a successor's outcomes: when SQL Server had to
        // wait for a row, the statement keeps that row's lock until it ends, also when the row has
        // lost the token, and the successor may need it. An UPDATE of its own releases such a row
        // before the next message, and so does each failure record. So a batch that waits holds only
        // rows with its own token, and among batches only the outcomes of earlier claims wait for
        // those. Batches cannot wait for each other in a circle, whatever the order of the messages.
        //
        // A lock wait that times out (error 1222) ends its UPDATE and not the command. The loop stops
        // there, or every later message could wait as long again. The error still reaches the reader.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            {SqlServerSql.DeclareNow}
            DECLARE @completed TABLE (message_id uniqueidentifier NOT NULL PRIMARY KEY);
            DECLARE @id uniqueidentifier, @position int = 0;
            WHILE @position < DATALENGTH(@ids) / {SqlServerSql.IdLength}
            BEGIN
                SET @id = {SqlServerSql.IdAt("@ids", "@position")};
                UPDATE {_table}
                SET dispatched_at = {SqlServerSql.Now}, lease_token = NULL, lease_until = NULL,
                    revision = revision + 1
                OUTPUT inserted.message_id INTO @completed
                WHERE message_id = @id AND lease_token = @token;
                IF @@ERROR = 1222 BREAK;
                SET @position += 1;
            END;
            SELECT message_id AS {OwnResultSet.Marker} FROM @completed;
            """
        );
        SqlServerSql.Ids(command, "ids", messageIds);
        SqlServerSql.Parameter(command, "token", leaseToken);

        var rows = await OwnResultSet.ReadAsync(command, CancellationToken.None);
        return rows.Select(row => (Guid)row[0]).ToHashSet();
    }

    /// <inheritdoc />
    protected override async Task<bool> RecordFailureAsync(
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken,
        AccountedFailure failure
    )
    {
        // Fenced by the token alone, as completion is.
        await using var command = SqlServerSql.Command(transaction, "");
        string available = SqlServerSql.FailureParameters(command, failure);
        command.CommandText = $"""
            {SqlServerSql.DeclareNow}
            UPDATE {_table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = {SqlServerSql.Now}, last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter = 1 THEN {SqlServerSql.Now} ELSE NULL END,
                available_at = {available},
                lease_token = NULL, lease_until = NULL
            WHERE message_id = @id AND lease_token = @token
            """;
        SqlServerSql.Parameter(command, "id", messageId);
        SqlServerSql.Parameter(command, "token", leaseToken);
        return await SqlServerSql.ExecuteCountAsync(command, CancellationToken.None) == 1;
    }
}
