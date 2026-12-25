using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.Messaging.WorkflowBehaviour;

// What a caller who cancelled receives from the EF connection and transaction sources while the
// connection opens. An opened SQLite database waits for nothing, so only the servers derive this.
public abstract class ServerOpenCancellationBehaviour(TestDatabase provider)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A connection string without pooling for a server on this local port.
    protected abstract string LocalServer(int port);

    [Theory]
    [InlineData("connection")]
    [InlineData("transaction")]
    public async Task Source_CancelledWhileTheServerDoesNotAnswer_ThrowsTheCallersCancellation(
        string source
    )
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        await using var database = Open(LocalServer(((IPEndPoint)server.LocalEndpoint).Port));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var opening = OpenAsync(source, database, caller.Token);
        using var client = await server.AcceptTcpClientAsync(Token);
        await client.GetStream().ReadExactlyAsync(new byte[1], Token);
        await caller.CancelAsync();

        await AssertCancelledAsync(opening, caller.Token);
    }

    [Theory]
    [InlineData("connection")]
    [InlineData("transaction")]
    public async Task Source_CancelledWhileAConnectionInterceptorsStatementWaits_ThrowsTheCallersCancellation(
        string source
    )
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        await using var holder = Open(connection);
        await holder.Database.ExecuteSqlRawAsync("CREATE SCHEMA setup", Token);
        await holder.Database.ExecuteSqlRawAsync("CREATE TABLE setup.tenants (id int)", Token);
        await using var held = await holder.Database.BeginTransactionAsync(Token);
        await holder.Database.ExecuteSqlRawAsync(provider.LockTableSql("setup", "tenants"), Token);
        await using var database = Open(connection, new ReadTenants());
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var opening = OpenAsync(source, database, caller.Token);
        await provider.WaitForBlockedSessionAsync(connection, Token);
        await caller.CancelAsync();

        await AssertCancelledAsync(opening, caller.Token);
    }

    private static async Task AssertCancelledAsync(Task opening, CancellationToken caller)
    {
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        Assert.Equal(caller, cancelled.CancellationToken);
    }

    private static Task OpenAsync(string source, Context database, CancellationToken caller) =>
        source == "connection"
            ? new EfOutboxConnectionSource<Context>(database).OpenAsync(caller)
            : new EfInboxTransactionSource<Context>(database).BeginAsync(caller);

    private Context Open(string connection, params IInterceptor[] interceptors) =>
        new(
            provider
                .Use(new DbContextOptionsBuilder<Context>(), connection)
                .AddInterceptors(interceptors)
                .Options
        );

    private sealed class Context(DbContextOptions<Context> options) : DbContext(options);

    private sealed class ReadTenants : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM setup.tenants";
            await command.ExecuteScalarAsync(cancellationToken);
        }
    }
}
