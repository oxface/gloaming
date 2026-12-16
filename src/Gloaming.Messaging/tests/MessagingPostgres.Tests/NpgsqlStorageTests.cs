using System.Data;
using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// The storage behaviour suite on PostgreSQL through plain Npgsql, as a consumer without EF (or
// with Dapper, which adds only extension methods on the same connection) calls it: the caller
// opens each connection, begins and ends each transaction and creates the tables from the
// package's DDL. Nothing is registered and no DbContext exists.
public sealed class NpgsqlStorageTests(PostgreSqlFixture postgres)
    : StorageBehaviour<NpgsqlStorageTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    [Fact]
    public void NeitherTheStorageNorThisConsumerReferencesEntityFrameworkCore()
    {
        static bool IsEf(System.Reflection.AssemblyName name) =>
            name.Name!.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal);

        Assert.DoesNotContain(typeof(PostgresOutbox<>).Assembly.GetReferencedAssemblies(), name =>
            IsEf(name)
        );
        Assert.DoesNotContain(typeof(NpgsqlStorageTests).Assembly.GetReferencedAssemblies(), name =>
            IsEf(name)
        );
    }

    protected override async Task<StorageHarness<Billing>> HarnessAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        var reads = new NpgsqlConnection(connection);
        await reads.OpenAsync(Token);
        foreach (string ddl in PostgresBilling.Ddl)
        {
            await using var command = new NpgsqlCommand(ddl, reads);
            await command.ExecuteNonQueryAsync(Token);
        }

        return new Harness(connection, reads);
    }

    private sealed class Harness(string connection, NpgsqlConnection reads)
        : PostgresBilling.Harness<Billing>
    {
        private readonly List<NpgsqlConnection> opened = [reads];

        public override DbConnection Reads => reads;

        public override async Task<StorageTransaction> BeginAsync()
        {
            var session = await OpenAsync();
            return new CallerTransaction(
                await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, Token)
            );
        }

        public override async Task<DbConnection> DispatchConnectionAsync() => await OpenAsync();

        public override async ValueTask DisposeAsync()
        {
            foreach (var each in opened)
                await each.DisposeAsync();
        }

        private async Task<NpgsqlConnection> OpenAsync()
        {
            var session = new NpgsqlConnection(connection);
            opened.Add(session);
            await session.OpenAsync(Token);
            return session;
        }
    }

    private sealed class CallerTransaction(NpgsqlTransaction transaction) : StorageTransaction
    {
        public override DbTransaction Transaction => transaction;

        public override Task CommitAsync() => transaction.CommitAsync(Token);

        public override Task RollbackAsync() => transaction.RollbackAsync(Token);

        public override ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
