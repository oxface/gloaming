using System.Data.Common;
using Gloaming.Messaging.Sqlite;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

// The workflow suite's database files; the storage suite creates its own.
[assembly: AssemblyFixture(typeof(SqliteFixture))]

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// The provided tables live in the connection's main database, beside the workflow table, whose
// schema EF's SQLite provider ignores.
public sealed partial class SqliteWorkflowBehaviour(SqliteFixture sqlite)
    : WorkflowBehaviour.WorkflowBehaviour(new SqliteDatabase(sqlite), "main")
{
    protected override string MessagingTablesSql =>
        SqliteMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqliteMessagingSchema.CreateInboxTableSql(Inbox);

    protected override IOutbox<TStore> CreateOutbox<TStore>() => new SqliteOutbox<TStore>(Outbox);

    protected override IServiceCollection AddMessaging<TStore>(IServiceCollection services) =>
        services
            .AddSqliteOutbox<TStore>(Outbox)
            .AddSqliteInbox<TStore>(Inbox)
            .AddSqliteInboxProcessor<TStore>(Inbox, new(TimeSpan.FromMilliseconds(1)));

    // Text equality is exact, so the variant is another primary key.
    [Theory]
    [InlineData("Workspace")]
    [InlineData("workspace ")]
    public Task TypeVariant_OfAStoredKey_FindsNoWorkflowAndStartsAnother(string type) =>
        AssertKeyVariantRunsNoTurn("alpha", type, taken: false);

    // EF begins IMMEDIATE, which takes the write lock, so competing turns never reach the optimistic
    // concurrency check that ServerWorkflowBehaviour proves.
    [Fact]
    public async Task CompetingTurn_WhileAnotherTurnsTransactionIsOpen_CannotBegin()
    {
        var connection = await Database();
        await using var first = Context(connection);
        await using var competitor = Context(Provider.WithWriterWait(connection, 1));
        await using var open = await first.Database.BeginTransactionAsync(Token);
        var excluded = await Assert.ThrowsAnyAsync<DbException>(() =>
            competitor.Database.BeginTransactionAsync(Token)
        );
        Assert.True(Provider.IsWriterExcluded(excluded), excluded.ToString());
    }
}
