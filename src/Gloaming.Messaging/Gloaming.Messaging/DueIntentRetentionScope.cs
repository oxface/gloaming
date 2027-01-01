namespace Gloaming.Messaging;

/// <summary>A scope whose released and suppressed due intents a worker deletes, and how long it
/// keeps them.</summary>
/// <remarks>An <see cref="IDueIntentRetentionSource{TStore}"/> lists it. Creating one deletes
/// nothing. The occurrence key and the message ID of a deleted due intent can be staged again. So
/// keep them longer than any retry of the change that staged them.</remarks>
public sealed record DueIntentRetentionScope
{
    /// <summary>Names a scope and its retention period, without contacting a database.</summary>
    /// <param name="scopeKey">The exact scope whose released and suppressed due intents are
    /// deleted.</param>
    /// <param name="period">How long a row is kept after it was released or suppressed, greater
    /// than zero. To keep the rows for good, do not list the scope.</param>
    /// <exception cref="ArgumentException"><see cref="MessagingStorageRules.AdmitKey"/> refuses
    /// <paramref name="scopeKey"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="period"/> is zero or
    /// negative.</exception>
    public DueIntentRetentionScope(string scopeKey, TimeSpan period)
    {
        MessagingStorageRules.AdmitKey(scopeKey, nameof(scopeKey));
        MessagingStorageRules.AdmitRetentionPeriod(period, nameof(period));

        ScopeKey = scopeKey;
        Period = period;
    }

    /// <summary>The exact scope whose released and suppressed due intents are deleted.</summary>
    public string ScopeKey { get; }

    /// <summary>How long a row is kept after it was released or suppressed.</summary>
    public TimeSpan Period { get; }
}
