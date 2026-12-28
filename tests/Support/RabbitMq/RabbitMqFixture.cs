using DotNet.Testcontainers.Containers;
using Testcontainers.RabbitMq;

namespace Gloaming.Tests.Infrastructure;

public sealed class RabbitMqFixture : IAsyncLifetime
{
    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder(
        "rabbitmq:4.4.2-management@sha256:55a4d0c7057da93a9888eaba861745a673c863b6fd161e2bb01f0de4802c1df5"
    ).Build();
    public string ConnectionString => _rabbitMq.GetConnectionString();

    public async ValueTask InitializeAsync() => await _rabbitMq.StartAsync();

    /// <summary>Runs a command, such as <c>rabbitmqctl</c>, inside the broker's container.</summary>
    public Task<ExecResult> ExecAsync(IList<string> command, CancellationToken cancellation) =>
        _rabbitMq.ExecAsync(command, cancellation);

    public async ValueTask DisposeAsync() => await _rabbitMq.DisposeAsync();
}
