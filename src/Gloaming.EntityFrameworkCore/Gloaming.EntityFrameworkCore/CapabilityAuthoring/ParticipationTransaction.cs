namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// The native transaction a staged-participation capability requires when it stages proposals and
/// when a save verifies them.
/// </summary>
/// <remarks>
/// <para>
/// Every requirement needs the context's current transaction with an active native
/// <see cref="System.Data.Common.DbTransaction"/>: one that still returns its connection and its
/// isolation level. <see cref="ParticipationTransactions.Current"/> runs this check, and a
/// <see cref="ParticipationScope{TProposal}"/> also requires the same wrapper on every later call in
/// the context lease. EF's wrapper stays current when the native transaction is committed, rolled
/// back or disposed underneath it, or its connection closes. The check rejects such a transaction
/// when the provider refuses either member with <see cref="InvalidOperationException"/> or
/// <see cref="ObjectDisposedException"/>, or returns no connection. Each driver the provider suites
/// run does one of these in every case: Npgsql refuses the isolation level of a committed or
/// rolled-back transaction and both members of a disposed one, and returns no connection once the
/// connection closes; Microsoft.Data.SqlClient and Microsoft.Data.Sqlite return no connection.
/// </para>
/// <para>
/// A provider that keeps returning both members after the transaction ends passes the check, and its
/// first command fails instead. Npgsql derives a native transaction's completion from its
/// connection's transaction status, and reuses the object, even a disposed one, for the next
/// transaction begun natively on that connection; once the connection is in a transaction again,
/// the object passes as the original. Microsoft.Data.Sqlite reports a transaction begun at
/// <see cref="System.Data.IsolationLevel.ReadCommitted"/> as
/// <see cref="System.Data.IsolationLevel.Serializable"/>, so <see cref="NativeReadCommitted"/>
/// rejects every SQLite transaction.
/// </para>
/// </remarks>
public enum ParticipationTransaction
{
    /// <summary>
    /// The current transaction wrapper, whose native transaction is still active. A
    /// <see cref="ParticipationScope{TProposal}"/> pins it.
    /// </summary>
    Pinned = 1,

    /// <summary>
    /// <see cref="Pinned"/>, with no ambient <see cref="System.Transactions.Transaction.Current"/> and no
    /// transaction enlisted on the context.
    /// </summary>
    Native = 2,

    /// <summary><see cref="Native"/>, at <see cref="System.Data.IsolationLevel.ReadCommitted"/> isolation.</summary>
    NativeReadCommitted = 3,
}
