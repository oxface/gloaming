using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Rendering;

/// <summary>
/// The sample's <see cref="KafkaIntakeWorker"/> in a host composed as a receive role would compose
/// it, over a consumer that records how the worker calls it.
/// </summary>
internal sealed class KafkaIntakeHost : IDisposable
{
    private readonly IHost host;

    internal KafkaIntakeHost(string connection, IConsumer<byte[], byte[]> consumer)
    {
        Consumer = RecordedConsumer.Create(consumer);
        var builder = Host.CreateEmptyApplicationBuilder(new());
        builder.Services.Configure<HostOptions>(options =>
            options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost
        );
        RenderServices.AddRendering(builder.Services, connection);
        builder.Services.AddSingleton(Consumer.Proxy);
        builder.Services.AddHostedService<KafkaIntakeWorker>();
        host = builder.Build();
        Worker = host.Services.GetServices<IHostedService>().OfType<KafkaIntakeWorker>().Single();
    }

    internal RecordedConsumer Consumer { get; }

    internal KafkaIntakeWorker Worker { get; }

    internal Task StartAsync(CancellationToken cancellationToken) =>
        host.StartAsync(cancellationToken);

    internal Task StopAsync(CancellationToken cancellationToken) =>
        host.StopAsync(cancellationToken);

    /// <summary>Runs the host until it stops itself or <paramref name="cancellationToken"/> stops it.</summary>
    internal Task RunAsync(CancellationToken cancellationToken) => host.RunAsync(cancellationToken);

    public void Dispose() => host.Dispose();
}

/// <summary>Forwards every call to a real consumer, recording each Consume thread and Close.</summary>
public class RecordedConsumer : DispatchProxy
{
    private IConsumer<byte[], byte[]> target = null!;
    private int poolConsumes;
    private int closes;

    internal static RecordedConsumer Create(IConsumer<byte[], byte[]> target)
    {
        var recorded = (RecordedConsumer)
            (object)Create<IConsumer<byte[], byte[]>, RecordedConsumer>();
        recorded.target = target;
        return recorded;
    }

    internal IConsumer<byte[], byte[]> Proxy => (IConsumer<byte[], byte[]>)(object)this;

    internal ConcurrentQueue<int> ConsumeThreads { get; } = new();

    internal int PoolConsumes => Volatile.Read(ref poolConsumes);

    internal bool Closed => Volatile.Read(ref closes) > 0;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (targetMethod.Name == nameof(IConsumer<,>.Consume))
        {
            ConsumeThreads.Enqueue(Environment.CurrentManagedThreadId);
            if (Thread.CurrentThread.IsThreadPoolThread)
                Interlocked.Increment(ref poolConsumes);
        }
        else if (targetMethod.Name == nameof(IConsumer<,>.Close))
        {
            Interlocked.Increment(ref closes);
        }

        try
        {
            return targetMethod.Invoke(target, args);
        }
        catch (TargetInvocationException failure) when (failure.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }
}
