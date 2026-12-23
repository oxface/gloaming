namespace Gloaming.Samples.Wholesale.Worker;

/// <summary>
/// The <c>ConnectionStrings</c> section: the two restricted logins, the two owner connections of
/// finite setup and RabbitMQ.
/// </summary>
public sealed class WorkerConnectionStrings
{
    public string? Sales { get; set; }

    public string? Inventory { get; set; }

    public string? SalesSetup { get; set; }

    public string? InventorySetup { get; set; }

    public string? RabbitMq { get; set; }

    internal string RequireSales() => Require(Sales, nameof(Sales));

    internal string RequireInventory() => Require(Inventory, nameof(Inventory));

    internal string RequireSalesSetup() => Require(SalesSetup, nameof(SalesSetup));

    internal string RequireInventorySetup() => Require(InventorySetup, nameof(InventorySetup));

    internal string RequireRabbitMq() => Require(RabbitMq, nameof(RabbitMq));

    private static string Require(string? value, string name) =>
        WorkerOptions.Require(value, nameof(WorkerOptions.ConnectionStrings) + ":" + name);
}
