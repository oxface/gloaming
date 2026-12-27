using System.Data.Common;

namespace Gloaming.Tests.Infrastructure;

// SQLite refuses to compile the chosen statement.
public sealed class FailingSqliteSession : FailingSession
{
    private readonly FailingSqliteConnection _connection;

    private FailingSqliteSession(FailingSqliteConnection connection)
        : base(connection) => _connection = connection;

    public static async Task<FailingSqliteSession> OpenAsync(
        string connection,
        CancellationToken cancellationToken
    )
    {
        var session = new FailingSqliteConnection(connection);
        await session.OpenAsync(cancellationToken);
        return new(session);
    }

    // The driver's default is IMMEDIATE, which takes the write lock.
    public override Task<DbTransaction> BeginAsync(CancellationToken cancellationToken) =>
        Task.FromResult<DbTransaction>(_connection.BeginTransaction(deferred: true));

    public override void FailAt(int statement, CancellationTokenSource? caller) =>
        _connection.FailAt(statement, caller);

    public override bool Caused(Exception? failure) => FailingSqliteConnection.Caused(failure);
}
