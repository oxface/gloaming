using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

// The scheduling behaviour suite on SQLite through plain Microsoft.Data.Sqlite. Caller transactions
// begin deferred, the hardest case: each operation must take the write lock itself.
public sealed class SqliteSchedulingTests : SchedulingBehaviour<SqliteSchedulingTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    // None of these writes a row, so only the lock taken before the read can hold the other writer
    // back. Without it that writer commits, and what the operation answered is already out of date.
    [Fact]
    public async Task SchedulingDecision_ThatWritesNothingInADeferredTransaction_BlocksAnotherWriter()
    {
        await using var harness = await CreateAsync<Billing>();
        var set = Set();
        await RegisterAsync(harness, set, Definition());
        await AddAsync(harness, set, "ana");
        var competitor = (SqliteConnection)await harness.Storage.DispatchConnectionAsync();
        competitor.DefaultTimeout = 1;
        foreach (
            var decision in new Func<DbTransaction, Task>[]
            {
                async tx =>
                    Assert.Equal(
                        DueIntentSuppression.Missing,
                        await harness.DueIntents().SuppressAsync(tx, Occurrence(), Token)
                    ),
                async tx =>
                    Assert.Equal(
                        new(0, false),
                        await harness
                            .DueIntents()
                            .SuppressPendingAsync(tx, Scope, Guid.NewGuid(), 10, Token)
                    ),
                async tx =>
                    Assert.Empty(
                        await harness
                            .DueIntents()
                            .ReleaseAsync(tx, Scope, Due.AddMinutes(-1), 10, Token)
                    ),
                async tx =>
                    Assert.Equal(
                        ContributionResult.Duplicate,
                        await harness.ContributionSets().AddAsync(tx, set, "ana", Value(), Token)
                    ),
                async tx =>
                    Assert.Equal(
                        ContributionTimeoutResult.NotDue,
                        await harness
                            .ContributionSets()
                            .TimeoutAsync(tx, set, Due.AddMinutes(-1), Token)
                    ),
            }
        )
            await harness.CommitAsync(async transaction =>
            {
                await decision(transaction);
                await using var write = competitor.CreateCommand();
                write.CommandText = "INSERT INTO \"invoices\" (id) VALUES ('competitor')";
                var busy = Assert.Throws<SqliteException>(() => write.ExecuteNonQuery());
                Assert.Equal(5, busy.SqliteErrorCode);
            });
    }

    // Every row gets one queue time, because this connection's clock stands still. The IDs descend, so
    // an order by ID is the reverse of the order the rows were written in, which dispatch must keep:
    // for messages enqueued one by one and for releases, whose occurrences were staged latest first.
    [Fact]
    public async Task OutboxRows_QueuedInOneMillisecond_AreDispatchedInTheOrderTheyWereWritten()
    {
        await using var harness = await CreateAsync<Billing>();
        var messages = Enumerable
            .Range(0, 10)
            .Select(index => new OutgoingMessage(
                new Guid(0xFF - index, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                "billing.route",
                "billing.reminder",
                1,
                Json("{}")
            ))
            .ToArray();
        var connection = (SqliteConnection)await harness.Storage.DispatchConnectionAsync();
        connection.CreateFunction("julianday", (string _) => 2460000.5, isDeterministic: true);

        await WriteAsync(tx => harness.Storage.Outbox.EnqueueAsync(tx, messages[0], Token));
        await WriteAsync(tx => harness.Storage.Outbox.EnqueueAsync(tx, messages[1], Token));
        for (int index = 8; index >= 2; index--)
            await WriteAsync(tx =>
                harness
                    .DueIntents()
                    .StageAsync(tx, Occurrence(), Due.AddMinutes(index), messages[index], Token)
            );
        foreach (int first in (int[])[2, 5, 8])
            await WriteAsync(async tx =>
                Assert.Equal(
                    messages[first..Math.Min(first + 3, 9)].Select(message => message.MessageId),
                    await harness.DueIntents().ReleaseAsync(tx, Scope, Due.AddDays(1), 3, Token)
                )
            );
        await WriteAsync(tx => harness.Storage.Outbox.EnqueueAsync(tx, messages[9], Token));

        Assert.Equal(
            1L,
            await harness.CountAsync(
                $"(SELECT DISTINCT available_at, queued_at FROM {harness.Storage.OutboxTable})"
            )
        );
        Assert.Equal(
            messages.Select(message => message.MessageId),
            (await DispatchAsync(harness)).Select(message => message.MessageId)
        );

        async Task WriteAsync(Func<DbTransaction, Task> write)
        {
            await using var transaction = connection.BeginTransaction(deferred: true);
            await write(transaction);
            await transaction.CommitAsync(Token);
        }
    }

    // What two releases do on a server without waiting. A release that skipped the held occurrences
    // would answer while the first is open; this one waits until its busy timeout ends the wait.
    [Fact]
    public async Task Release_BesideAnOpenRelease_FailsBusyAndTakesWhatIsLeftAfterTheCommit()
    {
        await using var harness = await CreateAsync<Billing>();
        List<Guid> staged = [];
        for (int index = 0; index < 3; index++)
            staged.Add((await StageAsync(harness, Occurrence(), Due.AddMinutes(index))).MessageId);

        var competitor = (SqliteConnection)await harness.Storage.DispatchConnectionAsync();
        competitor.DefaultTimeout = 1;
        await using (var first = await harness.Storage.BeginAsync())
        {
            Assert.Equal(
                staged[..2],
                await harness
                    .DueIntents()
                    .ReleaseAsync(first.Transaction, Scope, Due.AddDays(1), 2, Token)
            );
            await using (var second = competitor.BeginTransaction(deferred: true))
            {
                var busy = await Assert.ThrowsAsync<SqliteException>(() =>
                    harness.DueIntents().ReleaseAsync(second, Scope, Due.AddDays(1), 2, Token)
                );
                Assert.Equal(5, busy.SqliteErrorCode);
            }

            await first.CommitAsync();
        }

        Assert.Equal(staged[2..], await ReleaseAsync(harness, Due.AddDays(1)));
        Assert.Equal(3L, await OutboxAsync(harness));
    }

    // The driver ignores the token while it waits for the write lock, so a cancellation can arrive
    // when the envelopes are already copied. A trigger cancels at exactly that moment. The release
    // must then also mark the occurrences: a caller who commits would publish them twice.
    [Fact]
    public async Task Release_CancelledWhileItCopiesEnvelopes_StillMarksTheirOccurrencesReleased()
    {
        await using var harness = await CreateAsync<Billing>();
        await StageAsync(harness, Occurrence(), Due);
        await StageAsync(harness, Occurrence(), Due);
        var connection = (SqliteConnection)await harness.Storage.DispatchConnectionAsync();
        using var cancellation = new CancellationTokenSource();
        connection.CreateFunction("cancel_release", () =>
        {
            cancellation.Cancel();
            return 0;
        });
        await harness.ExecuteAsync(
            "CREATE TRIGGER cancelling AFTER INSERT ON \"billing\"\"outbox\" BEGIN SELECT cancel_release(); END"
        );

        await using (var transaction = connection.BeginTransaction(deferred: true))
        {
            var released = await harness
                .DueIntents()
                .ReleaseAsync(transaction, Scope, Due, 10, cancellation.Token);
            Assert.Equal(2, released.Count);
            await transaction.CommitAsync(Token);
        }

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(2L, await OutboxAsync(harness));
        Assert.Equal(2L, await IntentsAsync(harness, DueIntentState.Released));
    }

    // The foreign key between the tables resolves inside one database.
    [Theory]
    [InlineData("main", "sets")]
    [InlineData("other", "contributions")]
    public void ContributionTables_EqualOrInDifferentSchemas_AreRejectedBeforeConnecting(
        string schema,
        string name
    )
    {
        var sets = new StorageTable("main", "sets");
        var contributions = new StorageTable(schema, name);
        var services = new ServiceCollection();
        foreach (
            var call in new Action[]
            {
                () => SqliteMessagingSchema.CreateContributionTablesSql(sets, contributions),
                () => services.AddSqliteContributionSets<Billing>(sets, contributions),
            }
        )
            Assert.Equal("contributions", Assert.Throws<ArgumentException>(call).ParamName);

        Assert.Empty(services);
    }

    [Fact]
    public Task ClosedIntentRetention_WithAnInvalidScopeOrBatchSize_IsRejectedBeforeUsingTheTransaction() =>
        ClosedIntentRetention.RefusesInvalidArgumentsAsync(
            (scope, batchSize) =>
                SqliteDueIntentRetention.DeleteClosedBatchAsync(
                    new UntouchableTransaction(),
                    SqliteScheduling.DueIntents,
                    scope,
                    Due,
                    batchSize,
                    Token
                )
        );

    [Fact]
    public void Registration_OfDueIntentsAndContributionSets_ResolvesBothForTheirStore()
    {
        using var provider = new ServiceCollection()
            .AddSqliteOutbox<Billing>(SqliteBilling.Outbox)
            .AddSqliteDueIntents<Billing>(SqliteScheduling.DueIntents, SqliteBilling.Outbox)
            .AddSqliteContributionSets<Billing>(
                SqliteScheduling.Sets,
                SqliteScheduling.Contributions
            )
            .BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
            );
        using var scope = provider.CreateScope();

        Assert.IsType<SqliteDueIntents<Billing>>(
            scope.ServiceProvider.GetRequiredService<IDueIntents<Billing>>()
        );
        Assert.IsType<SqliteContributionSets<Billing>>(
            scope.ServiceProvider.GetRequiredService<IContributionSets<Billing>>()
        );
    }

    protected override Task<SchedulingHarness<Billing>> HarnessAsync() => CreateAsync<Billing>();

    // The scheduling tables beside SqliteBilling's.
    internal static async Task<SchedulingHarness<TStore>> CreateAsync<TStore>()
    {
        var harness = new SqliteScheduling.Harness<TStore>(
            await SqliteCaller.CreateAsync<TStore>(deferred: true)
        );
        await harness.ExecuteAsync(SqliteScheduling.Ddl);
        return harness;
    }
}
