namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

/// <summary>Whether a selected context may adopt a native transaction it did not begin.</summary>
public enum RlsAdoption
{
    /// <summary>The default: <c>UseTransaction</c> on a selected context is rejected.</summary>
    Reject = 1,

    /// <summary>Accepts an adopted native transaction on the context's connection only when the
    /// effective value of this context's setting in that transaction already equals the operation
    /// tenant. The check cannot tell a transaction-local value from a session value. Ambient
    /// transactions stay rejected.</summary>
    SameSettingAndTenant = 2,
}
