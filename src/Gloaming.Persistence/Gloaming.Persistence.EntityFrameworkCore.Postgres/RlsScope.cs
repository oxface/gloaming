namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

/// <summary>Where a selected context's PostgreSQL tenant setting may come from.</summary>
public enum RlsScope
{
    /// <summary>The default: every command needs a transaction this context began, which sets the
    /// tenant transaction-locally.</summary>
    Transaction = 1,

    /// <summary>Also accepts commands outside a transaction on a connection that EF opened for this
    /// context, which sets the tenant for that connection's session until EF closes it. Costs one
    /// extra round trip per EF-opened connection. Caller-supplied open connections stay
    /// transaction-only.</summary>
    TransactionOrConnection = 2,
}
