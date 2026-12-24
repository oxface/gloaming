namespace Gloaming.Messaging;

/// <summary>Database-clock lease and retry timing for one module's dispatcher.</summary>
public sealed record OutboxDispatchOptions
{
    /// <summary>Positive claim lifetime; 30 seconds by default.</summary>
    /// <remarks>The dispatcher cancels the publisher's token after three quarters of it and records that
    /// publication as a failure, leaving the rest for the record. Expiry permits another publisher. Keep the
    /// publisher's own deadline below the three quarters.</remarks>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Nonnegative delay before a failed publication becomes eligible again; 5 seconds by default.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Optional exact route keys eligible for claims; null, the default, selects all routes.</summary>
    /// <remarks>An empty collection is refused, because a list that came out empty by mistake must not claim
    /// every route. Blank and null entries are refused too. The dispatcher copies these keys at construction.
    /// Changed selection requires a fresh dispatcher. Selection filters delivery claims; overlapping selections
    /// still compete under the existing lease protocol. It does not authenticate an owner, tenant or
    /// publisher.</remarks>
    public IReadOnlyCollection<string>? RouteKeys { get; init; }
}
