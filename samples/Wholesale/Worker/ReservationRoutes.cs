namespace Gloaming.Samples.Wholesale.Worker;

// The route keys of the reservation messages, which both transports relay.
internal static class ReservationRoutes
{
    internal const string ReserveStock = "inventory.reserve-stock";
    internal const string ReleaseReservation = "inventory.release-reservation";
    internal const string ReservationOutcomes = "inventory.reservation-outcomes";

    // The routes the Sales outbox publishes.
    internal static readonly string[] SalesCommands = [ReserveStock, ReleaseReservation];
}
