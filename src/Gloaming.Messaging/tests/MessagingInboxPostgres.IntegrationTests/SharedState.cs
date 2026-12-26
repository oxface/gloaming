namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class SharedState
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public int Value { get; set; }
}
