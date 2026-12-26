using System.Collections.Concurrent;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class HandlerScenario
{
    public Func<InboxConsumer, IncomingMessage, CancellationToken, Task>? OnHandle { get; set; }
    public ConcurrentQueue<Guid> Contexts { get; } = new();
    public bool Reply { get; set; }
}
