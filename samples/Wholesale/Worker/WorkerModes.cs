namespace Gloaming.Samples.Wholesale.Worker;

// The values that select what the executable does: the maintenance flag, the transports and the
// roles. Hosts match on these, and their refusals are built from them.
internal static class WorkerModes
{
    internal const string RegenerateStock = "--regenerate-stock";

    internal const string Broker = "broker";
    internal const string Local = "local";

    internal const string Inventory = "inventory";
    internal const string Setup = "setup";
    internal const string Seed = "seed";
    internal const string Run = "run";
    internal const string RetryCompensation = "retry-compensation";

    // Broker roles.
    internal const string ReserveOrder = "reserve-order";
    internal const string ReadOrder = "read-order";
    internal const string InspectSalesOutbox = "inspect-sales-outbox";

    // Local roles.
    internal const string Start = "start";
    internal const string Read = "read";
}
