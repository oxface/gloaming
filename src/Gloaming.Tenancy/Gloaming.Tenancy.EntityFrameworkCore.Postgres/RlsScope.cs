namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

/// <summary>Where the tenant setting of a protected context's commands may come from.</summary>
public enum RlsScope
{
    /// <summary>The default: every command needs a transaction that sets the tenant
    /// transaction-locally, one that the context began or adopted.</summary>
    Transaction = 1,

    /// <summary>Also accepts commands outside a transaction on a connection that EF opened for the
    /// context.</summary>
    /// <remarks>The tenant is set for that connection's session until EF closes it, at the cost of
    /// one extra round trip per connection that EF opens. A connection that the application opened
    /// stays transaction-only, and a save still needs a transaction that the context began or
    /// adopted.</remarks>
    TransactionOrConnection = 2,
}
