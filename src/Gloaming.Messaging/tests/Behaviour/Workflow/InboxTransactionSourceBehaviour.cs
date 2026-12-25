using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.WorkflowBehaviour;

// What the EF inbox transaction source asks of the context, through each database's EF provider.
public abstract class InboxTransactionSourceBehaviour(TestDatabase provider)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Not every driver notices a transaction begun as SQL text, so the source asks for a closed
    // connection. The caller's commit fails where the server has no transaction left.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransactionSource_OnAContextWithAnOpenConnection_IsRejectedAndKeepsTheCallersWork(
        bool insideATransactionBegunAsText
    )
    {
        await using var database = new Context(
            provider
                .Use(
                    new DbContextOptionsBuilder<Context>(),
                    await provider.CreateDatabaseAsync(Token)
                )
                .Options
        );
        await database.Database.OpenConnectionAsync(Token);
        await RunAsync("CREATE TABLE notes (id int NOT NULL)");
        if (insideATransactionBegunAsText)
            await RunAsync("BEGIN TRANSACTION");
        await RunAsync("INSERT INTO notes VALUES (1)");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new EfInboxTransactionSource<Context>(database).BeginAsync(Token)
        );

        if (insideATransactionBegunAsText)
            await RunAsync("COMMIT");
        await database.Database.CloseConnectionAsync();
        Assert.Equal(
            1,
            await database
                .Database.SqlQueryRaw<int>("SELECT CAST(count(*) AS int) AS \"Value\" FROM notes")
                .SingleAsync(Token)
        );

        Task<int> RunAsync(string sql) => database.Database.ExecuteSqlRawAsync(sql, Token);
    }

    private sealed class Context(DbContextOptions<Context> options) : DbContext(options);
}
