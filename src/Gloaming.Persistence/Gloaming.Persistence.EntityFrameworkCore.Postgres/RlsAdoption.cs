namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

/// <summary>Whether a selected context may adopt a native transaction it did not begin.</summary>
public enum RlsAdoption
{
    /// <summary>The default: <c>UseTransaction</c> on a selected context is rejected.</summary>
    Reject = 1,

    /// <summary>Accepts an adopted transaction only while it is the open EF transaction that a
    /// selected context in the same operation scope began and initialized for this context's
    /// setting and the operation tenant, and only when the transaction's effective setting still
    /// equals that tenant. The adopting context is bound to that one owner lifetime: it can't
    /// commit or roll back the transaction, and after the owner commits, rolls back or disposes
    /// it, the adopting context's commands and savepoints are rejected, even if the native
    /// transaction object is reused.
    /// Transactions no participating owner began, including ones begun on a connection-scope
    /// session, and ambient transactions stay rejected.</summary>
    SameSettingAndTenant = 2,
}
