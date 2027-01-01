using System.Collections.Concurrent;
using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.WorkflowBehaviour;

// A module on EF Core that saves its own row and moves its reminders in one transaction of its
// context, through each database's EF provider, and the hosted workers that release them.
public abstract class EfDueIntentBehaviour(
    TestDatabase provider,
    StorageTable outboxTable,
    StorageTable dueIntentTable
) : EfSchedulingSuite(provider)
{
    protected abstract IDueIntents<WorkflowDatabase> DueIntents { get; }

    // The store writes at once on the context's transaction, so it needs no save, and a save that
    // fails after it takes its rows back with it: the same change then does the same again.
    [Fact]
    public async Task DueIntentWrites_BesideASave_LastOnlyWhenTheSaveSucceeds()
    {
        string connection = await DatabaseAsync();
        var existing = Guid.NewGuid();
        var suppressed = Key();
        var released = Key();
        var staged = Key();
        var release = Reminder(Guid.NewGuid());
        await SaveAsync(connection, existing, async transaction =>
        {
            await DueIntents.StageAsync(
                transaction,
                suppressed,
                Due,
                Reminder(Guid.NewGuid()),
                Token
            );
            await DueIntents.StageAsync(transaction, released, Due, release, Token);
        });

        await SaveFailsAsync(connection, existing, ChangeAsync);
        await AssertRowsAsync(outbox: 0, dueIntents: 2);
        await SaveAsync(connection, Guid.NewGuid(), ChangeAsync);
        await AssertRowsAsync(outbox: 1, dueIntents: 3);

        await using var observer = Context(connection);
        Assert.Equal(2, await observer.Set<Note>().CountAsync(Token));

        async Task AssertRowsAsync(int outbox, int dueIntents)
        {
            await using var read = Context(connection);
            Assert.Equal(outbox, await CountAsync(read, outboxTable));
            Assert.Equal(dueIntents, await CountAsync(read, dueIntentTable));
        }

        async Task ChangeAsync(DbTransaction transaction)
        {
            Assert.Equal(
                DueIntentSuppression.Suppressed,
                await DueIntents.SuppressAsync(transaction, suppressed, Token)
            );
            Assert.Equal(
                [release.MessageId],
                await DueIntents.ReleaseAsync(transaction, Scope, Due, 10, Token)
            );
            await DueIntents.StageAsync(
                transaction,
                staged,
                Due.AddDays(1),
                Reminder(Guid.NewGuid()),
                Token
            );
        }
    }

    // The two begin their first batches at the same moment, each time, and the backlog outlasts those
    // batches, so neither host finds it drained by the other. A deadlock, a busy database or a message
    // ID that is already in the outbox would be a logged failure.
    [Fact]
    public async Task Workers_OfTwoHosts_ReleaseEachOccurrenceOnceWithoutAFailure()
    {
        const int batchSize = 5;
        const int meetings = 10;
        string[] scopes = [Scope, "shipping"];
        string connection = await DatabaseAsync();
        HashSet<Guid> staged = [];
        await SaveAsync(connection, Guid.NewGuid(), async transaction =>
        {
            for (int index = 0; index < 4 * meetings * batchSize; index++)
            {
                var message = Reminder(Guid.NewGuid());
                staged.Add(message.MessageId);
                await DueIntents.StageAsync(
                    transaction,
                    new(scopes[index % 2], Guid.NewGuid(), Guid.NewGuid()),
                    DateTimeOffset.UnixEpoch.AddMinutes(index),
                    message,
                    Token
                );
            }
        });
        using var logs = new RecordingLogs();
        using var meeting = new Meeting(meetings);
        var first = new RecordedReleases(DueIntents);
        var second = new RecordedReleases(DueIntents);
        await using var firstHost = Host(first);
        await using var secondHost = Host(second);
        IHostedService[] workers =
        [
            firstHost.GetRequiredService<IHostedService>(),
            secondHost.GetRequiredService<IHostedService>(),
        ];

        await Task.WhenAll(workers.Select(worker => worker.StartAsync(Token)));
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
            bounded.CancelAfter(TimeSpan.FromSeconds(60));
            while (first.MessageIds.Count + second.MessageIds.Count < staged.Count)
                await Task.Delay(20, bounded.Token);
        }
        finally
        {
            await Task.WhenAll(workers.Select(worker => worker.StopAsync(Token)));
        }

        Assert.Empty(logs.Alerts());
        Assert.NotEmpty(first.MessageIds);
        Assert.NotEmpty(second.MessageIds);
        Assert.Equal(staged.Order(), first.MessageIds.Concat(second.MessageIds).Order());
        await using var observer = Context(connection);
        Assert.Equal(staged.Count, await CountAsync(observer, outboxTable));

        ServiceProvider Host(RecordedReleases releases)
        {
            var services = new ServiceCollection();
            logs.Install(services);
            services.AddDbContext<WorkflowDatabase>(options => Use(options, connection));
            services.AddSingleton<IDueIntents<WorkflowDatabase>>(releases);
            services.AddDueIntentScopes<WorkflowDatabase>(scopes);
            services.AddSingleton(meeting);
            services.AddScoped<EfInboxTransactionSource<WorkflowDatabase>>();
            services.AddScoped<IInboxTransactionSource<WorkflowDatabase>, MeetingSource>();
            services.AddDueIntentWorker<WorkflowDatabase>(
                new() { IdleDelay = TimeSpan.FromMilliseconds(20) },
                batchSize
            );
            return services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
            );
        }
    }

    // Lets two callers go on together, the given number of times, and then any caller at once.
    private sealed class Meeting(int times) : IDisposable
    {
        private readonly SemaphoreSlim _arrivals = new(1, 1);
        private TaskCompletionSource _partner = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private bool _waiting;
        private int _left = times;

        public async Task ArriveAsync(CancellationToken cancellationToken)
        {
            Task partner;
            await _arrivals.WaitAsync(cancellationToken);
            try
            {
                if (_left == 0)
                    return;

                if (_waiting)
                {
                    _waiting = false;
                    _left--;
                    _partner.SetResult();
                    _partner = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    return;
                }

                _waiting = true;
                partner = _partner.Task;
            }
            finally
            {
                _arrivals.Release();
            }

            await partner.WaitAsync(cancellationToken);
        }

        public void Dispose() => _arrivals.Dispose();
    }

    private sealed class MeetingSource(
        EfInboxTransactionSource<WorkflowDatabase> source,
        Meeting meeting
    ) : IInboxTransactionSource<WorkflowDatabase>
    {
        public async Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken)
        {
            await meeting.ArriveAsync(cancellationToken);
            return await source.BeginAsync(cancellationToken);
        }
    }

    // The store, with the message IDs that one host released.
    private sealed class RecordedReleases(IDueIntents<WorkflowDatabase> store)
        : IDueIntents<WorkflowDatabase>
    {
        public ConcurrentQueue<Guid> MessageIds { get; } = [];

        public async Task<IReadOnlyList<Guid>> ReleaseAsync(
            DbTransaction transaction,
            string scopeKey,
            DateTimeOffset cutoff,
            int maxCount,
            CancellationToken cancellationToken
        )
        {
            var released = await store.ReleaseAsync(
                transaction,
                scopeKey,
                cutoff,
                maxCount,
                cancellationToken
            );
            foreach (var messageId in released)
                MessageIds.Enqueue(messageId);

            return released;
        }

        public Task StageAsync(
            DbTransaction transaction,
            DueIntentKey key,
            DateTimeOffset dueAt,
            OutgoingMessage message,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<DueIntentSuppression> SuppressAsync(
            DbTransaction transaction,
            DueIntentKey key,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<DueIntentBatchSuppression> SuppressPendingAsync(
            DbTransaction transaction,
            string scopeKey,
            Guid scheduleId,
            int maxCount,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }
}
