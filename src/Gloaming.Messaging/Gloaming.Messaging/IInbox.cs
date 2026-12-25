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
    /// (ReadCommitted on PostgreSQL and SQL Server). A redelivery of a retained identity is
    /// AlreadyReceived when <see cref="RetainedIncoming.HasSameContent"/> holds, on every database;
    /// other retained content throws InboxMessageConflictException. A receipt removed by retention
    /// can queue again. Three conflicting-key
    /// observations that find no row throw without acceptance; native SELECT/RLS visibility remains
    /// consumer-owned. Each store bounds the payload's size with its own budget,
    /// <see cref="Gloaming.Json.JsonAdmission.DefaultMaximumBytes"/> (1 MiB of UTF-8 JSON text) unless configured
    /// otherwise; classify a refusal as an invalid envelope, as for a failed construction.
    /// </remarks>
    /// <param name="transaction">The receiver's open transaction; the receiver commits it.</param>
    /// <param name="subscriptionKey">The receiver's stable processing registration.</param>
    /// <param name="message">The admitted incoming envelope.</param>
    /// <param name="cancellationToken">Cancels intake.</param>
    /// <returns>The provisional intake outcome.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed. SQLite can't interrupt a wait for its write lock, which ends with the driver's
    /// exception instead.</exception>
    /// <exception cref="ArgumentException">The subscription key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    /// <exception cref="System.Text.Json.JsonException">The payload's JSON text is longer than the
    /// store's budget; nothing is read or written.</exception>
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
