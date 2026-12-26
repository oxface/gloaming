namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class HandledItem
{
    public Guid Id { get; set; }
    public int Value { get; set; }
}
