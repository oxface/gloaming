using System.Data.Common;
using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// Deliberately tenant-free, direct JSON, no Wholesale/codec dependency.
public static class RebuildConsumer
{
    public static CancellationToken Token => TestContext.Current.CancellationToken;

    public static LedgerDatabase Open(
        TestDatabase provider,
        string connection,
        DbCommandInterceptor? commands = null
    )
    {
        var options = new DbContextOptionsBuilder<LedgerDatabase>().UseLedger(provider, connection);
        if (commands is not null)
            options.AddInterceptors(commands);
        return new(options.Options);
    }

    public static async Task<(string Connection, Guid Id)> SeedAsync(TestDatabase provider)
    {
        string connection = await provider.CreateDatabaseAsync(Token);
        Guid id = Guid.NewGuid();
        await using var database = Open(provider, connection);
        await database.Database.EnsureCreatedAsync(Token);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        Assert.Null(await store.GetForWritingAsync(id, cancellationToken: Token));
        var aggregate = Ledger.Create(id);
        aggregate.Move(5);
        await store.AppendAsync(aggregate, Token);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return (connection, id);
    }

    // Runs hand-written SQL outside EF; each statement runs in its own batch.
    public static async Task ExecuteAsync(
        TestDatabase provider,
        string connection,
        params IEnumerable<string> statements
    )
    {
        await using var database = provider.Connect(connection);
        await database.OpenAsync(Token);
        foreach (string sql in statements)
        {
            await using var command = database.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(Token);
        }
    }

    // A quoted ledger table, as hand-written SQL names it.
    public static string LedgerTable(TestDatabase provider, string table) =>
        provider.Table("ledger", table);

    // Hand-written damage to the inline state, outside EF.
    public static string SetStateSql(TestDatabase provider, string json) =>
        $"UPDATE {LedgerTable(provider, "balances")} SET {provider.Quote("State")} = '{json}'";

    public static string SetStateVersionSql(TestDatabase provider, long version) =>
        $"UPDATE {LedgerTable(provider, "balances")} SET {provider.Quote("Version")} = {version}";

    public static string DeleteStateSql(TestDatabase provider) =>
        $"DELETE FROM {LedgerTable(provider, "balances")}";

    public static async Task AssertCommittedAsync(
        TestDatabase provider,
        string connection,
        Guid id,
        int amount = 15,
        long version = 2
    )
    {
        await using var database = Open(provider, connection);
        var header = await database.Set<LedgerStream>().SingleAsync(row => row.Id == id, Token);
        var balance = await database
            .Set<BalanceRow>()
            .SingleAsync(row => row.LedgerId == id, Token);
        Assert.Equal(version, header.Version);
        Assert.Equal(header.Version, balance.Version);
        Assert.Equal(header.UpdatedAt, balance.RecordedAt);
        Assert.Equal(amount, balance.State.Deserialize<Balance>()!.Amount);
        Assert.Equal(
            version,
            await database.Set<StoredEventRecord>().LongCountAsync(row => row.StreamId == id, Token)
        );
    }

    // An identifier as the context's EF provider renders it in the SQL it generates.
    public static string Generated(DbContext database, string identifier, string? schema = null) =>
        database.GetService<ISqlGenerationHelper>().DelimitIdentifier(identifier, schema);

    // A failed save's entries and inner exception chain, with each DbException's SqlState, as
    // evidence when a classification proof fails.
    public static string Chain(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        var lines = new List<string>();
        if (failure is DbUpdateException save)
            lines.Add(
                "Entries: "
                    + string.Join(", ", save.Entries.Select(entry => entry.Metadata.ClrType.Name))
            );

        for (Exception? item = failure; item is not null; item = item.InnerException)
            lines.Add(
                item is DbException native
                    ? $"{item.GetType().FullName} SqlState={native.SqlState ?? "null"}: {item.Message}"
                    : $"{item.GetType().FullName}: {item.Message}"
            );

        return string.Join(Environment.NewLine, lines);
    }
}
