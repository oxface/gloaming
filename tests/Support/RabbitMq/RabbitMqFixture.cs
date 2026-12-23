using DotNet.Testcontainers.Containers;
using Testcontainers.RabbitMq;

namespace Gloaming.Tests.Infrastructure;

public sealed class RabbitMqFixture : IAsyncLifetime
{
    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder(
        "rabbitmq:4.3.6-management@sha256:54cb013d76cd1fd6c0a0708f34062ad61c452bb6f016b434c6c33f1a765d2b58"
    ).Build();
    public string ConnectionString => _rabbitMq.GetConnectionString();

    public async ValueTask InitializeAsync() => await _rabbitMq.StartAsync();

    /// <summary>Runs a command, such as <c>rabbitmqctl</c>, inside the broker's container.</summary>
    public Task<ExecResult> ExecAsync(IList<string> command, CancellationToken cancellation) =>
        _rabbitMq.ExecAsync(command, cancellation);

    public async ValueTask DisposeAsync() => await _rabbitMq.DisposeAsync();
}
