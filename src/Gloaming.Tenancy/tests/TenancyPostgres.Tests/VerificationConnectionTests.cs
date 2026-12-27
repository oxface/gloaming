using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Transactions;
using Gloaming.Tenancy;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Tenancy.Postgres.Tests;

// What the two verifiers require of the connection that they are given, and that they leave it to
// the caller. A connection that is refused passes once what was wrong with it is gone.
[Collection(nameof(LaneProof))]
public sealed class VerificationConnectionTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerTransaction_BegunThroughNpgsqlOrAsText_IsRejectedAndKeepsItsWork(
        bool asText
    )
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var model = Ledger();
        await using var connection = await OpenAsync(proof.Runtime);
        await using var transaction = asText ? null : await connection.BeginTransactionAsync(Token);
        if (asText)
            await ExecuteAsync(connection, "BEGIN");

        await ExecuteAsync(connection, "CREATE TEMPORARY TABLE kept (id int)");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRls.VerifyAsync(model, connection, Token)
        );

        if (transaction is null)
            await ExecuteAsync(connection, "COMMIT");
        else
            await transaction.CommitAsync(Token);

        await ExecuteAsync(connection, "INSERT INTO kept VALUES (1)");
        Assert.Equal(2, (await TenantRls.VerifyAsync(model, connection, Token)).Count);
    }

    // The connection opened before the ambient transaction and has no part in it.
    [Fact]
    public async Task AmbientTransaction_AroundVerification_IsRejected()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var model = Ledger();
        await using var connection = await OpenAsync(proof.Runtime);
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                TenantRls.VerifyAsync(model, connection, Token)
            );

        Assert.Equal(2, (await TenantRls.VerifyAsync(model, connection, Token)).Count);
    }

    [Fact]
    public async Task ClosedConnection_OnVerification_IsRejectedAndStaysClosed()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var model = Ledger();
        await using var connection = new NpgsqlConnection(proof.Runtime);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRls.VerifyAsync(model, connection, Token)
        );

        Assert.IsType<InvalidOperationException>(refusal.InnerException); // Npgsql's own.
        Assert.Equal(ConnectionState.Closed, connection.State);
        await connection.OpenAsync(Token);
        Assert.Equal(2, (await TenantRls.VerifyAsync(model, connection, Token)).Count);
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    // The connection behind the wrapper passes.
    [Fact]
    public async Task ConnectionThatIsNotNpgsqls_OnVerification_IsRejected()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var model = Ledger();
        await using var native = await OpenAsync(proof.Runtime);
        await using var wrapper = new WrappingConnection(native);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRls.VerifyAsync(model, wrapper, Token)
        );

        Assert.Equal(2, (await TenantRls.VerifyAsync(model, native, Token)).Count);
    }

    [Fact]
    public async Task LaneConnection_ThatIsClosedOrNotNpgsqls_IsRejected()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using var connection = new NpgsqlConnection(proof.Lane);

        await AssertLaneRefusedAsync(connection);
        Assert.Equal(ConnectionState.Closed, connection.State);

        await connection.OpenAsync(Token);
        await using (var wrapper = new WrappingConnection(connection))
            await AssertLaneRefusedAsync(wrapper);

        await TenantRls.VerifyLaneAsync(connection, AccountsDatabase.LaneRole, Token);
        Assert.Equal(ConnectionState.Open, connection.State);
        // It would refuse a transaction that the first one left on the connection.
        await TenantRls.VerifyLaneAsync(connection, AccountsDatabase.LaneRole, Token);
    }

    // In a repeatable read transaction the check would pass a login that got BYPASSRLS since the
    // snapshot.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaneVerification_InTheCallersTransaction_IsRejectedAndKeepsItsWork(
        bool asText
    )
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using var connection = await OpenAsync(proof.Lane);
        await using var transaction = asText ? null : await connection.BeginTransactionAsync(Token);
        if (asText)
            await ExecuteAsync(connection, "BEGIN");

        await ExecuteAsync(
            connection,
            $"UPDATE workspace.accounts SET name = 'Kept' WHERE id = '{AccountsDatabase.AlphaAccount}'"
        );

        await AssertLaneRefusedAsync(connection);

        if (transaction is null)
            await ExecuteAsync(connection, "COMMIT");
        else
            await transaction.CommitAsync(Token);

        Assert.Equal("Beta,Kept", await proof.AdminNamesAsync(Token));
        await TenantRls.VerifyLaneAsync(connection, AccountsDatabase.LaneRole, Token);
    }

    // The connection opened before the ambient transaction and has no part in it.
    [Fact]
    public async Task LaneVerification_InAnAmbientTransaction_IsRejected()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using var connection = await OpenAsync(proof.Lane);
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            await AssertLaneRefusedAsync(connection);

        await TenantRls.VerifyLaneAsync(connection, AccountsDatabase.LaneRole, Token);
    }

    private static Task<InvalidOperationException> AssertLaneRefusedAsync(
        DbConnection connection
    ) =>
        Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRls.VerifyLaneAsync(connection, AccountsDatabase.LaneRole, Token)
        );

    // Only the model is used, so the context has no connection.
    private static LedgerDatabase Ledger() =>
        new(
            new DbContextOptionsBuilder<LedgerDatabase>().UseNpgsql().Options,
            new TenantContextAccessor()
        );

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Token);
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
    }

    // As a profiler wraps the connection of a driver.
    private sealed class WrappingConnection(DbConnection inner) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString
        {
            get => inner.ConnectionString;
            set => inner.ConnectionString = value;
        }

        public override string Database => inner.Database;

        public override string DataSource => inner.DataSource;

        public override string ServerVersion => inner.ServerVersion;

        public override ConnectionState State => inner.State;

        public override void ChangeDatabase(string databaseName) =>
            inner.ChangeDatabase(databaseName);

        public override void Close() => inner.Close();

        public override void Open() => inner.Open();

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            inner.BeginTransaction(isolationLevel);

        protected override DbCommand CreateDbCommand() => inner.CreateCommand();
    }
}
