namespace Gloaming.Messaging.Postgres.Tests;

public sealed class MaintenanceProbe
{
    public int Id { get; set; }
    public string RequiredValue { get; set; } = null!;
}
