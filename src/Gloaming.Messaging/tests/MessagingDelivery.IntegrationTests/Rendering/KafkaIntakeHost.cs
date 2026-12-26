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
    private readonly IHost _host;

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
        _host = builder.Build();
        Worker = _host.Services.GetServices<IHostedService>().OfType<KafkaIntakeWorker>().Single();
    }

    internal RecordedConsumer Consumer { get; }

    internal KafkaIntakeWorker Worker { get; }

    internal Task StartAsync(CancellationToken cancellationToken) =>
        _host.StartAsync(cancellationToken);

    internal Task StopAsync(CancellationToken cancellationToken) =>
        _host.StopAsync(cancellationToken);

    /// <summary>Runs the host until it stops itself or <paramref name="cancellationToken"/> stops it.</summary>
    internal Task RunAsync(CancellationToken cancellationToken) =>
        _host.RunAsync(cancellationToken);

    public void Dispose() => _host.Dispose();
}
