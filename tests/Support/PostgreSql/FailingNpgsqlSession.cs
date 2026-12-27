using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Npgsql;

namespace Gloaming.Tests.Infrastructure;

// PostgreSQL ends the session at the chosen statement. Npgsql's tracing calls back for each command,
// after Npgsql looked at the token and before it sends the command, so the command always meets the
// ended session.
public sealed class FailingNpgsqlSession : FailingSession
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlDataSource _source;
    private readonly ActivityListener _listener;
    private readonly Countdown _countdown;

    private FailingNpgsqlSession(
        NpgsqlConnection connection,
        NpgsqlDataSource source,
        ActivityListener listener,
        Countdown countdown
    )
        : base(connection) =>
        (_connection, _source, _listener, _countdown) = (connection, source, listener, countdown);

    public static async Task<FailingNpgsqlSession> OpenAsync(
        string connection,
        CancellationToken cancellationToken
    )
    {
        var countdown = new Countdown();
        var builder = new NpgsqlDataSourceBuilder(connection);
        builder.ConfigureTracing(tracing =>
            tracing.ConfigureCommandEnrichmentCallback((_, _) => countdown.Next())
        );
        var source = builder.Build();
        var listener = new ActivityListener
        {
            ShouldListenTo = activities => activities.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        return new(
            await source.OpenConnectionAsync(cancellationToken),
            source,
            listener,
            countdown
        );
    }

    public override async Task<DbTransaction> BeginAsync(CancellationToken cancellationToken) =>
        await _connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

    public override void FailAt(int statement, CancellationTokenSource? caller) =>
        _countdown.Start(statement, () =>
        {
            End();
            caller?.Cancel();
        });

    // Cancels the caller at the statement with this number, counted from the next one. The server
    // isn't running it yet and so ignores the request: the statement ends as it does by itself.
    public void CancelAt(int statement, CancellationTokenSource caller) =>
        _countdown.Start(statement, caller.Cancel);

    public override bool Caused(Exception? failure) =>
        failure is PostgresException { SqlState: PostgresErrorCodes.AdminShutdown };

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _source.DisposeAsync();
        _listener.Dispose();
    }

    // Returns once the server process is gone, for at most five seconds.
    private void End()
    {
        using var other = _source.OpenConnection();
        using var end = new NpgsqlCommand("SELECT pg_terminate_backend(@pid, 5000)", other);
        end.Parameters.AddWithValue("pid", _connection.ProcessID);
        if (end.ExecuteScalar() is not true)
            throw new InvalidOperationException("The session did not end.");
    }

    private sealed class Countdown
    {
        private int _statement;
        private Action? _reached;

        public void Start(int statement, Action reached) =>
            (_statement, _reached) = (statement, reached);

        // Zero counts nothing, so the statements of the action itself are not counted.
        public void Next()
        {
            if (_statement > 0 && --_statement == 0)
                _reached!();
        }
    }
}
