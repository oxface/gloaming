using System.Data.Common;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// A scope whose context uses a connection that the consumer has already opened.
public abstract class RegenerationConnectionBehaviour(TestDatabase provider)
    : RegenerationProof(provider)
{
    // Not every driver notices a transaction begun as SQL text, so the regenerator asks for a closed
    // connection. The caller's commit fails where the server has no transaction left.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Regeneration_OnAContextWithAnOpenConnection_IsRejectedAndKeepsTheCallersWork(
        bool insideATransactionBegunAsText
    )
    {
        var (connection, id) = await SeedAsync(Provider);
        await ExecuteAsync(Provider, connection, SetStateSql(Provider, """{"Amount":99}"""));
        await using var container = Services(connection).BuildServiceProvider();
        await using (var open = Provider.Connect(connection))
        {
            await open.OpenAsync(Token);
            if (insideATransactionBegunAsText)
                await RunAsync(open, "BEGIN TRANSACTION");
            await RunAsync(
                open,
                $"INSERT INTO {LedgerTable(Provider, "labels")} VALUES ('caller')"
            );

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Executor(container, scope =>
                        scope.GetRequiredService<LedgerDatabase>().Database.SetDbConnection(open)
                    )
                    .RegenerateAsync(id, new(), Token)
            );

            if (insideATransactionBegunAsText)
                await RunAsync(open, "COMMIT");
        }

        await AssertCommittedAsync(Provider, connection, id, 99);
        await using var database = Open(Provider, connection);
        Assert.Equal(1, await database.Set<LedgerLabel>().CountAsync(Token));
    }

    private static async Task RunAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }
}
