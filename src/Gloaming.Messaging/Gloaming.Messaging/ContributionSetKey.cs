namespace Gloaming.Messaging;

/// <summary>The complete identity of one contribution set: the consumer's scope, work item and
/// generation.</summary>
/// <remarks>None of them grants authority.</remarks>
public sealed record ContributionSetKey
{
    /// <summary>Checks the identity without contacting a database.</summary>
    /// <param name="scopeKey">The scope, ordinal and independent of the envelopes' tenant. The
    /// timeout signal is released by this scope.</param>
    /// <param name="workId">The consumer's work item.</param>
    /// <param name="generationId">The generation, never reused after the set closes.</param>
    /// <exception cref="ArgumentException"><paramref name="scopeKey"/> is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses, or an identity is empty.</exception>
    public ContributionSetKey(string scopeKey, Guid workId, Guid generationId)
    {
        MessagingStorageRules.AdmitKey(scopeKey, nameof(scopeKey));
        ArgumentOutOfRangeException.ThrowIfEqual(workId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(generationId, Guid.Empty);

        ScopeKey = scopeKey;
        WorkId = workId;
        GenerationId = generationId;
    }

    /// <summary>The scope.</summary>
    public string ScopeKey { get; }

    /// <summary>The consumer's work item.</summary>
    public Guid WorkId { get; }

    /// <summary>The generation of the work item.</summary>
    public Guid GenerationId { get; }
}
