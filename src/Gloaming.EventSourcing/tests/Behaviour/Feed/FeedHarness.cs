using System.Data.Common;
using System.Globalization;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.FeedProof;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.FeedBehaviour;

// One database's part of the feed suite: the consumer's source and output tables, the feed
// installed beside them, and the few statements the suite writes in that database's SQL. Each
// test creates its own database.
public abstract class FeedHarness(TestDatabase database)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public TestDatabase Database => database;

    // Where the feed's tables live and where the consumer's tables live.
    public abstract EventFeedLocation Location { get; }
    public abstract string SourceSchema { get; }

    public EventFeedSource[] Sources => FeedConsumer.Sources(SourceSchema);

    public abstract EventFeed Feed { get; }

    public abstract string InstallSql(IEnumerable<EventFeedSource> sources);

    // Creates the consumer's ledger, reviews and output tables.
    protected abstract string SchemaSql { get; }

    // A consumer or feed table, quoted.
    public string Table(string name) => database.Table("app", name);

    public abstract string FeedTable(string name);

    // A SQL expression that binds a JSON text parameter to the payload column's type.
    public abstract string JsonParameter(string name);

    // How the consumer's writer binds a UUID and an instant: natively on PostgreSQL, as EF stores
    // them on SQLite (upper-case text, text with seven fractional digits).
    public abstract object Uuid(Guid id);
    public abstract object Instant(DateTimeOffset at);

    // The README's inspection query, with @name and @generation, returning the active
    // generation, the definition and the cursor.
    public abstract string ObservationSql { get; }

    // A connection string for an observer limited to the inspection query's grants, where the
    // database has roles.
    public virtual Task<string> ObserverAsync(string connection) => Task.FromResult(connection);

    // Whether the feed's own checks refused a source or a row, not something else in the database.
    public abstract bool IsFeedRefusal(DbException exception);

    // Reads from the catalog the names of what an installation creates; no row without a feed.
    public abstract string FeedObjectsSql { get; }

    // Opens a session whose connection string gives its commands this timeout.
    public abstract Task<RecordedSession> RecordAsync(string connection, int timeoutSeconds);

    public async Task<string> CreateAsync(bool install = true)
    {
        string connection = await database.CreateDatabaseAsync(Token);
        await SqlAsync(connection, SchemaSql);
        if (install)
            await InstallAsync(connection);

        return connection;
    }

    public async Task InstallAsync(string connection, IEnumerable<EventFeedSource>? sources = null)
    {
        await using var session = await OpenAsync(connection);
        await using var transaction = await session.BeginTransactionAsync(Token);
        await using var command = session.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = InstallSql(sources ?? Sources);
        await command.ExecuteNonQueryAsync(Token);
        await transaction.CommitAsync(Token);
    }

    public async Task<DbConnection> OpenAsync(string connection)
    {
        var session = database.Connect(connection);
        await session.OpenAsync(Token);
        return session;
    }

    public async Task SqlAsync(string connection, string sql)
    {
        await using var session = await OpenAsync(connection);
        await using var command = session.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    public async Task<object?> ScalarAsync(string connection, string sql)
    {
        await using var session = await OpenAsync(connection);
        await using var command = session.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(Token);
    }

    public async Task<long> CountAsync(string connection, string table) =>
        Convert.ToInt64(
            await ScalarAsync(connection, $"SELECT count(*) FROM {table}"),
            CultureInfo.InvariantCulture
        );

    public async Task<FeedPage> ReadAsync(string connection, FeedCursor after, FeedLimits limits)
    {
        await using var session = await OpenAsync(connection);
        return await Feed.ReadAsync(session, null, after, limits, Token);
    }

    public FeedCursor Start => FeedCursor.Start(Location.FeedId);

    public ServiceProvider Services(string connection, params IInterceptor[] interceptors) =>
        new ServiceCollection()
            .AddDbContext<Views>(options =>
                database.Use(options, connection).AddInterceptors(interceptors)
            )
            .BuildServiceProvider();

    // The same over a context whose execution strategy retries.
    public ServiceProvider RetryingServices(
        string connection,
        int maxRetryCount,
        Action<DbContextOptionsBuilder> configure
    ) =>
        new ServiceCollection()
            .AddDbContext<Views>(options =>
                configure(database.UseRetries(options, connection, maxRetryCount))
            )
            .BuildServiceProvider();

    public ProjectionRunner<Views> Runner(ServiceProvider services) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), Feed);

    public async Task LedgerAsync(
        DbTransaction transaction,
        long version,
        int amount,
        string name = "ledger.adjusted",
        Guid? stream = null,
        Guid? id = null
    )
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"INSERT INTO {Table("ledger")}(id, stream_id, version, name, schema, recorded_at, payload) VALUES(@id, @stream, @version, @name, 1, @at, {JsonParameter("payload")})";
        Parameter(command, "id", Uuid(id ?? Guid.NewGuid()));
        Parameter(command, "stream", Uuid(stream ?? StreamId));
        Parameter(command, "version", version);
        Parameter(command, "name", name);
        Parameter(command, "at", Instant(RecordedAt));
        Parameter(command, "payload", Payload(amount));
        await command.ExecuteNonQueryAsync(Token);
    }

    public async Task LedgerAsync(
        string connection,
        long version,
        int amount,
        string name = "ledger.adjusted",
        Guid? stream = null
    )
    {
        await using var session = await OpenAsync(connection);
        await using var transaction = await session.BeginTransactionAsync(Token);
        await LedgerAsync(transaction, version, amount, name, stream);
        await transaction.CommitAsync(Token);
    }

    public async Task ReviewAsync(
        DbTransaction transaction,
        string tenant,
        string review,
        long version,
        string payload = "{}"
    )
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"INSERT INTO {Table("reviews")}(tenant, id, review, version, name, schema, payload) VALUES(@tenant, @id, @review, @version, 'review.contributed', 1, {JsonParameter("payload")})";
        Parameter(command, "tenant", tenant);
        Parameter(command, "id", Uuid(Guid.NewGuid()));
        Parameter(command, "review", review);
        Parameter(command, "version", version);
        Parameter(command, "payload", payload);
        await command.ExecuteNonQueryAsync(Token);
    }

    public async Task ReviewAsync(
        string connection,
        string tenant,
        string review,
        long version,
        string payload = "{}"
    )
    {
        await using var session = await OpenAsync(connection);
        await using var transaction = await session.BeginTransactionAsync(Token);
        await ReviewAsync(transaction, tenant, review, version, payload);
        await transaction.CommitAsync(Token);
    }

    public async Task<(string? Active, string? Definition, string? Cursor)> ObserveAsync(
        string connection,
        string name,
        string generation,
        CancellationToken token
    )
    {
        await using var session = database.Connect(connection);
        await session.OpenAsync(token);
        await using var query = session.CreateCommand();
        query.CommandText = ObservationSql;
        Parameter(query, "name", name);
        Parameter(query, "generation", generation);
        await using var reader = await query.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        var state = (ReadOptional(0), ReadOptional(1), ReadOptional(2));
        Assert.False(await reader.ReadAsync(token));
        return state;

        string? ReadOptional(int column) =>
            reader.IsDBNull(column) ? null : reader.GetString(column);
    }

    public static void Parameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
