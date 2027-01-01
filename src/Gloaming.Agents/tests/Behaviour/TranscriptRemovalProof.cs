using System.Text.Json;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Agents.Behaviour;

// What the proofs of appends around a removal share. Every entry is old, so a removal leaves only the
// last one. The contexts map the heads unless a proof asks for one that doesn't.
public abstract class TranscriptRemovalProof(TestDatabase provider) : PersistenceProof(provider)
{
    protected static DateTimeOffset Old { get; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Appends 1, then 2 and 3 after the late transaction has read, and removes 1 and 2 if asked. The
    // late append then chooses 2, and returns how it was refused.
    protected async Task<Exception> RefuseAppendFromAnOlderViewAsync(
        Func<DemoContext, Task<IDbContextTransaction>> beginLate,
        Func<DemoContext, Task<IDbContextTransaction>> beginOther,
        bool removes,
        bool startsWithAHead = true
    )
    {
        var connection = await StartedAsync(startsWithAHead);
        Exception refused;
        await using (var late = OpenWithHeads(connection))
        {
            await using var appending = await beginLate(late);
            Assert.Single(await Transcript(late).ReadAsync(cancellationToken: Token));
            await FollowAsync(connection, beginOther, removes);

            refused = await Assert.ThrowsAnyAsync<Exception>(() => AppendAsync(late));
        }

        await AssertNumberingGoesOnAsync(connection, removes);
        return refused;
    }

    // The same with a late append that has already chosen 2 when the others start. Its connection can
    // have settings of its own, and its open transaction can be inspected after the refusal.
    protected async Task<Exception> RefuseOverlappingAppendAsync(
        Func<DemoContext, Task<IDbContextTransaction>> begin,
        bool removes,
        bool startsWithAHead = true,
        Func<string, string>? connectLate = null,
        Func<DemoContext, Task>? inspectRefused = null
    )
    {
        var connection = await StartedAsync(startsWithAHead);
        var gate = new SaveGate();
        Exception refused;
        await using (var late = OpenWithHeads(connectLate?.Invoke(connection) ?? connection, gate))
        {
            await using var appending = await begin(late);
            var append = AppendAsync(late);
            // An append that fails before its save never reaches the gate.
            await await Task.WhenAny(gate.Reached, append);
            Assert.True(gate.Reached.IsCompletedSuccessfully);
            try
            {
                await FollowAsync(connection, begin, removes);
            }
            finally
            {
                gate.Open();
                await ((Task)append).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            refused = await Assert.ThrowsAnyAsync<Exception>(() => append);
            if (inspectRefused is not null)
                await inspectRefused(late);
        }

        await AssertNumberingGoesOnAsync(connection, removes);
        return refused;
    }

    protected static Task<int> RemoveAsync(DemoContext database) =>
        ConversationTranscriptRetention.DeleteBatchAsync(
            database,
            database.Partition,
            Old.AddDays(1),
            1000,
            Token
        );

    protected static async Task<long> AppendAsync(DemoContext database) =>
        (
            await Transcript(database)
                .AppendAsync(
                    Guid.NewGuid(),
                    "message",
                    1,
                    JsonSerializer.SerializeToElement("value"),
                    Old,
                    Token
                )
        ).Sequence;

    protected Task<long> AppendNextAsync(string connection) =>
        AppendNextAsync(connection, BeginAsync);

    protected Task RemoveAndCommitAsync(string connection) =>
        RemoveAndCommitAsync(connection, BeginAsync);

    // An append by a host that doesn't map the heads.
    protected async Task<long> AppendNextWithoutHeadsAsync(string connection)
    {
        await using var database = Open(connection);
        return await CommitAsync(database, BeginAsync, AppendAsync);
    }

    protected async Task<long[]> SequencesAsync(string connection)
    {
        await using var database = Open(connection);
        return await database
            .Set<ConversationEntry>()
            .OrderBy(x => x.Sequence)
            .Select(x => x.Sequence)
            .ToArrayAsync(Token);
    }

    private static Task<IDbContextTransaction> BeginAsync(DemoContext database) =>
        database.Database.BeginTransactionAsync(Token);

    protected async Task<string> StartedAsync(bool withAHead)
    {
        var connection = await DatabaseAsync();
        Assert.Equal(
            1,
            withAHead
                ? await AppendNextAsync(connection)
                : await AppendNextWithoutHeadsAsync(connection)
        );
        return connection;
    }

    private async Task FollowAsync(
        string connection,
        Func<DemoContext, Task<IDbContextTransaction>> begin,
        bool removes
    )
    {
        Assert.Equal(2, await AppendNextAsync(connection, begin));
        Assert.Equal(3, await AppendNextAsync(connection, begin));
        if (removes)
            Assert.Equal(2, await RemoveAndCommitAsync(connection, begin));
    }

    private async Task AssertNumberingGoesOnAsync(string connection, bool removed)
    {
        long[] left = removed ? [3] : [1, 2, 3];
        Assert.Equal(left, await SequencesAsync(connection));
        Assert.Equal(4, await AppendNextAsync(connection));
    }

    private async Task<long> AppendNextAsync(
        string connection,
        Func<DemoContext, Task<IDbContextTransaction>> begin
    )
    {
        await using var database = OpenWithHeads(connection);
        return await CommitAsync(database, begin, AppendAsync);
    }

    private async Task<int> RemoveAndCommitAsync(
        string connection,
        Func<DemoContext, Task<IDbContextTransaction>> begin
    )
    {
        await using var database = OpenWithHeads(connection);
        return await CommitAsync(database, begin, RemoveAsync);
    }

    private static async Task<T> CommitAsync<T>(
        DemoContext database,
        Func<DemoContext, Task<IDbContextTransaction>> begin,
        Func<DemoContext, Task<T>> operation
    )
    {
        await using var transaction = await begin(database);
        var result = await operation(database);
        await transaction.CommitAsync(Token);
        return result;
    }

    // Holds the first save until it is opened. The append has chosen its sequence by then.
    private sealed class SaveGate : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _reached = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _opened = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task Reached => _reached.Task;

        public void Open() => _opened.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            _reached.TrySetResult();
            await _opened.Task.WaitAsync(cancellationToken);
            return result;
        }
    }
}
