using System.Text.Json;

namespace Gloaming.Messaging;

/// <summary>Rebuilds a retained envelope from stored values through current envelope admission.</summary>
/// <remarks>
/// A store reads the envelope columns as text and calls these methods after it holds the row, so a
/// retained row that current admission rejects can be dead-lettered under that hold instead of failing
/// before it. Each method parses the stored JSON text and runs the envelope's constructor. A
/// <see cref="JsonException"/> or <see cref="ArgumentException"/> means the retained values can no
/// longer be admitted; both repeat on every attempt.
/// </remarks>
public static class RetainedEnvelope
{
    /// <summary>Rebuilds a retained outgoing envelope.</summary>
    /// <param name="messageId">The retained delivery identity.</param>
    /// <param name="routeKey">The retained route key.</param>
    /// <param name="messageName">The retained wire-contract alias.</param>
    /// <param name="schemaVersion">The retained wire-contract version.</param>
    /// <param name="payload">The retained JSON payload as text.</param>
    /// <param name="tenantKey">The retained tenant metadata, if any.</param>
    /// <param name="correlationId">The retained correlation identity, if any.</param>
    /// <param name="causationId">The retained causation identity, if any.</param>
    /// <param name="traceParent">The retained W3C trace parent, if any.</param>
    /// <param name="traceState">The retained W3C trace state, if any.</param>
    /// <returns>The admitted envelope.</returns>
    /// <exception cref="JsonException">The payload is not JSON.</exception>
    /// <exception cref="ArgumentException">Current admission rejects a retained value.</exception>
    public static OutgoingMessage Outgoing(
        Guid messageId,
        string routeKey,
        string messageName,
        int schemaVersion,
        string payload,
        string? tenantKey,
        string? correlationId,
        string? causationId,
        string? traceParent,
        string? traceState
    )
    {
        ArgumentNullException.ThrowIfNull(payload);

        using var document = JsonDocument.Parse(payload);
        return new(
            messageId,
            routeKey,
            messageName,
            schemaVersion,
            document.RootElement,
            tenantKey,
            correlationId,
            causationId,
            traceParent,
            traceState
        );
    }

    /// <summary>Rebuilds a retained incoming envelope.</summary>
    /// <param name="messageId">The retained delivery identity.</param>
    /// <param name="producerKey">The retained producer namespace.</param>
    /// <param name="messageName">The retained wire-contract alias.</param>
    /// <param name="schemaVersion">The retained wire-contract version.</param>
    /// <param name="payload">The retained JSON payload as text.</param>
    /// <param name="tenantKey">The retained tenant metadata, if any.</param>
    /// <param name="correlationId">The retained correlation identity, if any.</param>
    /// <param name="causationId">The retained causation identity, if any.</param>
    /// <param name="traceParent">The retained W3C trace parent, if any.</param>
    /// <param name="traceState">The retained W3C trace state, if any.</param>
    /// <returns>The admitted envelope.</returns>
    /// <exception cref="JsonException">The payload is not JSON.</exception>
    /// <exception cref="ArgumentException">Current admission rejects a retained value.</exception>
    public static IncomingMessage Incoming(
        Guid messageId,
        string producerKey,
        string messageName,
        int schemaVersion,
        string payload,
        string? tenantKey,
        string? correlationId,
        string? causationId,
        string? traceParent,
        string? traceState
    )
    {
        ArgumentNullException.ThrowIfNull(payload);

        using var document = JsonDocument.Parse(payload);
        return new(
            messageId,
            producerKey,
            messageName,
            schemaVersion,
            document.RootElement,
            tenantKey,
            correlationId,
            causationId,
            traceParent,
            traceState
        );
    }
}
