using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// A read may run without a transaction, but not outside the one that the caller believes it is in.
// The caller's transaction was committed underneath EF, which keeps it as the context's current one.
public abstract class EndedTransactionReadBehaviour(TestDatabase provider)
{
    [Theory]
    [InlineData("history")]
    [InlineData("state")]
    public async Task Read_AfterTheTransactionEndedUnderneathEf_IsRejectedBeforeAnyQuery(
        string read
    )
    {
        var (connection, _) = await SeedAsync(provider);
        var commands = new CommandTrace();
        await using var database = Open(provider, connection, commands);
        var stream = await database.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
        Func<Task> reading =
            read == "history"
                ? () =>
                    new LedgerHistoryReader(database).ReadAsync(stream, cancellationToken: Token)
                : () =>
                    new InlineStateReader<LedgerStream, BalanceRow>(database).ReadAsync(
                        stream,
                        Token
                    );
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await reading();
        await transaction.GetDbTransaction().CommitAsync(Token);
        commands.Commands.Clear();

        await Assert.ThrowsAsync<InvalidOperationException>(reading);

        Assert.Empty(commands.Commands);
    }
}
