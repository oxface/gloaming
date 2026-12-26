namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

public sealed class BusinessState
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public int Amount { get; set; }
}
