using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Confluent.Kafka;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Rendering;

/// <summary>Forwards every call to a real consumer, recording each Consume thread and Close.</summary>
public class RecordedConsumer : DispatchProxy
{
    private IConsumer<byte[], byte[]> _target = null!;
    private int _poolConsumes;
    private int _closes;

    internal static RecordedConsumer Create(IConsumer<byte[], byte[]> target)
    {
        var recorded = (RecordedConsumer)
            (object)Create<IConsumer<byte[], byte[]>, RecordedConsumer>();
        recorded._target = target;
        return recorded;
    }

    internal IConsumer<byte[], byte[]> Proxy => (IConsumer<byte[], byte[]>)(object)this;

    internal ConcurrentQueue<int> ConsumeThreads { get; } = new();

    internal int PoolConsumes => Volatile.Read(ref _poolConsumes);

    internal bool Closed => Volatile.Read(ref _closes) > 0;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);

        if (targetMethod.Name == nameof(IConsumer<,>.Consume))
        {
            ConsumeThreads.Enqueue(Environment.CurrentManagedThreadId);
            if (Thread.CurrentThread.IsThreadPoolThread)
                Interlocked.Increment(ref _poolConsumes);
        }
        else if (targetMethod.Name == nameof(IConsumer<,>.Close))
        {
            Interlocked.Increment(ref _closes);
        }

        try
        {
            return targetMethod.Invoke(_target, args);
        }
        catch (TargetInvocationException failure) when (failure.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }
}
