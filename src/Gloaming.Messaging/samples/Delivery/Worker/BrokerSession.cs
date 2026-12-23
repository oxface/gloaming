using Gloaming.Messaging.RabbitMQ;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Gloaming.Samples.Messaging.Worker;

// Queue/role selection stays in the consumer; the optional integration owns native lifetime.
internal sealed class BrokerSession(RabbitMqSession session, IChannel channel, string queue)
    : IAsyncDisposable
{
    internal IChannel Channel => channel;
    internal string Queue => queue;

    internal Task WaitForTerminalShutdownAsync(CancellationToken intentionalStop) =>
        session.WaitForTerminalShutdownAsync(intentionalStop);

    internal static async Task<BrokerSession> OpenAsync(
        IConfiguration configuration,
        bool createQueue,
        ILogger? logger,
        CancellationToken cancellation
    )
    {
        string queue = configuration["RabbitMQ:Queue"]
            ?? throw new InvalidOperationException("Configure RabbitMQ:Queue.");
        string address = configuration["RabbitMQ:Uri"]
            ?? throw new InvalidOperationException("Configure RabbitMQ:Uri.");
        var session = await RabbitMqSession.OpenAsync(
            new ConnectionFactory
            {
                Uri = new Uri(address),
                AutomaticRecoveryEnabled = false,
                ClientProvidedName = "messaging-worker-" + configuration["role"],
                // Also bounds the internal channel-zero close during disposal.
                ContinuationTimeout = TimeSpan.FromSeconds(5),
            },
            TimeSpan.FromSeconds(5),
            logger,
            cancellation
        );
        try
        {
            var channel = await session.CreateChannelAsync(new(true, true), cancellation);
            if (createQueue)
                await channel.QueueDeclareAsync(
                    queue,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    cancellationToken: cancellation
                );
            else
                await channel.QueueDeclarePassiveAsync(queue, cancellation);

            return new(session, channel, queue);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => session.DisposeAsync();
}
