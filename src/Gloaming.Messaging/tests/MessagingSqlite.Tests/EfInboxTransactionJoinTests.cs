using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.Sqlite.Tests;

// The pooled context that the EF join refuses as the worker starts. EfInboxWorkerBehaviour proves on
// every database that a joined context saves with its step.
public sealed class EfInboxTransactionJoinTests
{
    private const string Subscription = "billing";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The pool would give the step's connection to the context's next user. A worker of size 1 joins
    // nothing, so there the pool stays usable.
    [Theory]
    [InlineData(2, true)]
    [InlineData(1, false)]
    public async Task InboxWorker_OverAPooledContext_IsRefusedAtStartupOnlyForALargerBatchSize(
        int batchSize,
        bool refused
    )
    {
        var services = new ServiceCollection();
        services
            .AddLogging()
            .AddDbContextPool<Billing>(options => options.UseSqlite("Data Source=:memory:"))
            .AddSqliteInboxProcessor<Billing>(SqliteBilling.Inbox, TimeSpan.Zero)
            .AddInboxHandler<Billing, UnusedHandler>(Subscription)
            .AddEfInboxTransactionSource<Billing>()
            .AddInboxWorker<Billing>(
                Subscription,
                new() { IdleDelay = TimeSpan.FromHours(1), FailureDelay = TimeSpan.FromHours(1) },
                batchSize
            );
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetRequiredService<IHostedService>();

        if (refused)
        {
            var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                worker.StartAsync(Token)
            );
            Assert.Contains(nameof(Billing), refusal.Message);
            return;
        }

        await worker.StartAsync(Token);
        await worker.StopAsync(Token);
    }

    public sealed class Billing(DbContextOptions<Billing> options) : DbContext(options);

    private sealed class UnusedHandler : IInboxHandler<Billing>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
