namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// The native transaction a staged-participation capability requires when it stages proposals and
/// when a save verifies them.
/// </summary>
/// <remarks>
/// Every requirement needs the context's current transaction, the same wrapper on every later call in
/// the context lease, and a native <see cref="System.Data.Common.DbTransaction"/> that still has its
/// connection. A completed or disposed transaction no longer has one.
/// </remarks>
public enum ParticipationTransaction
{
    /// <summary>The pinned transaction wrapper, still connected.</summary>
    Pinned = 1,

    /// <summary>
    /// <see cref="Pinned"/>, with no ambient <see cref="System.Transactions.Transaction.Current"/> and no
    /// transaction enlisted on the context.
    /// </summary>
    Native = 2,

    /// <summary><see cref="Native"/>, at <see cref="System.Data.IsolationLevel.ReadCommitted"/> isolation.</summary>
    NativeReadCommitted = 3,
}
