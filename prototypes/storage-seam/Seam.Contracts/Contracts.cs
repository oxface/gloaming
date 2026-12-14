using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging;

namespace Seam.Contracts;

// Prototype of the storage-neutral contracts that would move into Gloaming.Messaging.
// Nothing here references EF Core or a database driver: only System.Data.Common base types.
// TStore is an unconstrained key naming one module's store (an EF context type, or any marker).

/// <summary>Schema-qualified table identity. Each database package quotes it with its own rule.</summary>
public sealed record StorageTable
{
    public StorageTable(string schema, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (schema.Contains('\0') || name.Contains('\0'))
            throw new ArgumentException("Identifiers cannot contain NUL.");
        Schema = schema;
        Name = name;
    }

    public string Schema { get; }
    public string Name { get; }
}

/// <summary>Produce side: inserts now, on the caller's open transaction. Commit makes it dispatchable.</summary>
public interface IOutbox<TStore>
{
    Task EnqueueAsync(
        DbTransaction transaction,
        OutgoingMessage message,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Dispatch side: owns short transactions on the caller's connection, never across publication.</summary>
public interface IOutboxDispatcher<TStore>
{
    Task<OutboxDispatchResult> DispatchNextAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default
    );
}

public enum OutboxDispatchResult
{
    NoWork = 1,
    Published = 2,
    ClaimLost = 3,
    FailureRecorded = 4,
}

public sealed record OutboxDispatchOptions
{
    public OutboxDispatchOptions(TimeSpan leaseDuration, TimeSpan retryDelay)
    {
        if (leaseDuration <= TimeSpan.Zero || retryDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        LeaseDuration = leaseDuration;
        RetryDelay = retryDelay;
    }

    public TimeSpan LeaseDuration { get; }
    public TimeSpan RetryDelay { get; }
}

public abstract record OutboxFailureDecision
{
    private OutboxFailureDecision() { }

    public sealed record RetryAfter(TimeSpan Delay, string Code) : OutboxFailureDecision;

    public sealed record DeadLetter(string Code) : OutboxFailureDecision;
}

public sealed record OutboxFailure(OutgoingMessage Message, Exception Exception, long FailureCount);

public interface IOutboxFailurePolicy<TStore>
{
    OutboxFailureDecision Decide(OutboxFailure failure);
}

/// <summary>Shared rule (public helper the database packages call; it never calls them back).</summary>
public static class OutboxFailureRules
{
    public const int MaximumCodeLength = 128;

    public static (string Code, TimeSpan? RetryDelay) Normalize(OutboxFailureDecision? decision) =>
        decision switch
        {
            OutboxFailureDecision.RetryAfter retry when retry.Delay >= TimeSpan.Zero => (
                Code(retry.Code),
                retry.Delay
            ),
            OutboxFailureDecision.DeadLetter dead => (Code(dead.Code), null),
            _ => throw new InvalidOperationException(
                "An outbox failure policy must select nonnegative delayed retry or dead-letter state."
            ),
        };

    private static string Code(string code) =>
        !string.IsNullOrWhiteSpace(code) && code.Length <= MaximumCodeLength
            ? code
            : throw new InvalidOperationException("Invalid failure code.");
}

/// <summary>Shared rule: rebuild a retained envelope through current admission.</summary>
public static class RetainedEnvelope
{
    public static OutgoingMessage Outgoing(
        Guid messageId,
        string routeKey,
        string messageName,
        int schemaVersion,
        string payload,
        string? tenantKey
    )
    {
        using var document = JsonDocument.Parse(payload);
        return new(
            messageId,
            routeKey,
            messageName,
            schemaVersion,
            document.RootElement,
            tenantKey
        );
    }

    public static IncomingMessage Incoming(
        Guid messageId,
        string producerKey,
        string messageName,
        int schemaVersion,
        string payload
    )
    {
        using var document = JsonDocument.Parse(payload);
        return new(messageId, producerKey, messageName, schemaVersion, document.RootElement);
    }
}

public enum InboxReceiveResult
{
    Queued = 1,
    AlreadyReceived = 2,
}

public enum InboxProcessingResult
{
    NoWork = 1,
    Processed = 2,
    FailureRecorded = 3,
}

/// <summary>What a handler receives: the message and the transaction its local effects join.</summary>
public sealed record InboxDelivery(IncomingMessage Message, DbTransaction Transaction);

public interface IInboxHandler<TStore>
{
    Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken);
}

public interface IInbox<TStore>
{
    Task<InboxReceiveResult> ReceiveAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IncomingMessage message,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Runs one delivery inside the caller's transaction. The caller commits.</summary>
public interface IInboxProcessor<TStore>
{
    Task<InboxProcessingResult> ProcessNextAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IInboxHandler<TStore> handler,
        CancellationToken cancellationToken = default
    );
}

public sealed record ReceiptKey(string Scope, string Operation, Guid OperationId);

/// <summary>A null Result means the caller may execute and must retain in the same transaction.</summary>
public sealed record ReceiptAttempt(string? Result);
