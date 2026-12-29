using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MessagingThroughput;

internal static class Hosts
{
    public static IHost Dispatchers<TPublisher>(
        Db db,
        TPublisher publisher,
        int workers,
        LogCollector log,
        Attempts attempts,
        bool ef = false,
        int batchSize = 1
    )
        where TPublisher : class, IMessagePublisher
    {
        var builder = new HostApplicationBuilder(
            new HostApplicationBuilderSettings { DisableDefaults = true }
        );
        builder.Logging.AddProvider(log);
        builder.Services.AddSingleton<IHostLifetime, UnhandledSignalsLifetime>();
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(attempts);
        builder.Services.AddSingleton(publisher);
        if (ef)
        {
            db.AddEf(builder.Services);
            db.AddDispatcher<BenchContext, TPublisher>(builder.Services);
            builder.Services.AddEfOutboxConnectionSource<BenchContext>();
            for (int i = 0; i < workers; i++)
                builder.Services.AddOutboxWorker<BenchContext>(
                    new WorkerPollingOptions(),
                    batchSize
                );
        }
        else
        {
            db.AddDispatcher<Store, TPublisher>(builder.Services);
            builder.Services.AddScoped<IOutboxConnectionSource<Store>, PlainConnectionSource>();
            for (int i = 0; i < workers; i++)
                builder.Services.AddOutboxWorker<Store>(new WorkerPollingOptions(), batchSize);
        }

        return builder.Build();
    }

    public static IHost Processors(
        Db db,
        HandlerWork work,
        int workers,
        LogCollector log,
        InboxTimes times,
        int batchSize = 1
    )
    {
        var builder = new HostApplicationBuilder(
            new HostApplicationBuilderSettings { DisableDefaults = true }
        );
        builder.Logging.AddProvider(log);
        builder.Services.AddSingleton<IHostLifetime, UnhandledSignalsLifetime>();
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(work);
        builder.Services.AddSingleton(times);
        db.AddInboxProcessor(builder.Services);
        builder.Services.AddInboxHandler<Store, BenchHandler>(Db.Subscription);
        builder.Services.AddScoped<IInboxTransactionSource<Store>, PlainTransactionSource>();
        for (int i = 0; i < workers; i++)
            builder.Services.AddInboxWorker<Store>(
                Db.Subscription,
                new WorkerPollingOptions(),
                batchSize
            );
        return builder.Build();
    }
}
