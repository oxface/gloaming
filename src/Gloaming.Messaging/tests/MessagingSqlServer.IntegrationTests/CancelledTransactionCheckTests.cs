using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Gloaming.Messaging.StorageBehaviour;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Dispatch and table verification first ask the server for an open transaction. SqlClient can report
// a command cancelled at that moment as an InvalidOperationException, the type of its refusals. On a
// server that is a race, so these tests use a connection that always reports it that way.
public sealed class CancelledTransactionCheckTests
{
    private const string DriverMessage = "Operation cancelled by user.";

    [Fact]
    public Task Dispatch_CancelledDuringItsTransactionCheck_ThrowsTheDriversException() =>
        ThrowsTheDriversExceptionAsync(
            (connection, cancellationToken) =>
                new SqlServerOutboxDispatcher<CancelledTransactionCheckTests>(
                    new StorageTable("billing", "outbox"),
                    new RecordingPublisher(),
                    new OutboxDispatchOptions()
                ).DispatchNextAsync(connection, cancellationToken)
        );

    [Fact]
    public Task TableVerification_CancelledDuringItsTransactionCheck_ThrowsTheDriversException() =>
        ThrowsTheDriversExceptionAsync(
            (connection, cancellationToken) =>
                SqlServerMessagingSchema.VerifyOutboxTableAsync(
                    connection,
                    new StorageTable("billing", "outbox"),
                    cancellationToken
                )
        );

    private static async Task ThrowsTheDriversExceptionAsync(
        Func<DbConnection, CancellationToken, Task> operation
    )
    {
        using var stop = new CancellationTokenSource();
        await using var connection = new CancelledConnection(stop);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation(connection, stop.Token)
        );

        Assert.Equal(DriverMessage, failure.Message);
    }

    // Open, and cancels the token while its one command runs.
    private sealed class CancelledConnection(CancellationTokenSource stop) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override string Database => throw new NotSupportedException();

        public override string DataSource => throw new NotSupportedException();

        public override string ServerVersion => throw new NotSupportedException();

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) =>
            throw new NotSupportedException();

        public override void Close() => throw new NotSupportedException();

        public override void Open() => throw new NotSupportedException();

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => new CancelledCommand(stop);
    }

    private sealed class CancelledCommand(CancellationTokenSource stop) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get; set; } = "";

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; }

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; }

        protected override DbParameterCollection DbParameterCollection =>
            throw new NotSupportedException();

        protected override DbTransaction? DbTransaction { get; set; }

        public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            await stop.CancelAsync();
            throw new InvalidOperationException(DriverMessage);
        }

        public override void Cancel() => throw new NotSupportedException();

        public override int ExecuteNonQuery() => throw new NotSupportedException();

        public override object? ExecuteScalar() => throw new NotSupportedException();

        public override void Prepare() => throw new NotSupportedException();

        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            throw new NotSupportedException();
    }
}
