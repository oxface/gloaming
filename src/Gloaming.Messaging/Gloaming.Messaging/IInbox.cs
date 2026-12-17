using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Retained intake on the receiver's open transaction; never commits.</summary>
/// <typeparam name="TStore">The key naming the module's inbox registration, such as its EF context
/// type. It is never resolved to a store.</typeparam>
public interface IInbox<TStore>
{
    /// <summary>Inserts or compares retained work. Commit before acknowledging the transport.</summary>
    /// <remarks>
    /// Requires no ambient transaction; the storage package states the isolation it requires
    /// (ReadCommitted on PostgreSQL and SQL Server). Retained incompatible content throws
    /// InboxMessageConflictException. A receipt removed by retention can queue again. Three conflicting-key
    /// observations that find no row throw without acceptance; native SELECT/RLS visibility remains
    /// consumer-owned.
    /// </remarks>
    /// <param name="transaction">The receiver's open transaction; the receiver commits it.</param>
    /// <param name="subscriptionKey">The receiver's stable processing registration.</param>
    /// <param name="message">The admitted incoming envelope.</param>
    /// <param name="cancellationToken">Cancels intake.</param>
    /// <returns>The provisional intake outcome.</returns>
    Task<InboxReceiveResult> ReceiveAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IncomingMessage message,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Provisional intake outcome; neither value proves the caller's transaction committed.</summary>
public enum InboxReceiveResult
{
    /// <summary>This transaction inserted retained work.</summary>
    Queued = 1,

    /// <summary>Equivalent retained work already exists, pending or completed.</summary>
    AlreadyReceived = 2,
}
