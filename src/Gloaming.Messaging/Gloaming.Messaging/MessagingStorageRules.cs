namespace Gloaming.Messaging;

/// <summary>
/// The option rules every outbox and inbox store applies before it touches the database: dispatcher
/// and processor options and retention batch sizes.
/// </summary>
/// <remarks>
/// <see cref="OutboxDispatcher{TStore}"/> and <see cref="InboxProcessor{TStore}"/> apply the option
/// rules when they are constructed, and each database package's registration applies them too, so
/// invalid options fail at registration. The rules never call back into storage; each store keeps
/// its own SQL, locking and type mapping. <see cref="MessagingFailureRules"/> holds the rules for
/// recorded failures and <see cref="DeadLetterPageRequest"/> those for dead-letter queries.
/// </remarks>
public static class MessagingStorageRules
{
    /// <summary>The largest batch one retention call deletes.</summary>
    public const int MaximumRetentionBatchSize = 1000;

    /// <summary>Checks a dispatcher's options and copies its route selection.</summary>
    /// <param name="options">The lease, default retry delay and optional route selection.</param>
    /// <returns>The options with the route keys copied into a new collection, so later changes to the
    /// caller's collection don't change the selection.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or the retry delay is
    /// negative.</exception>
    /// <exception cref="ArgumentException">The route selection is empty or holds a blank key.</exception>
    public static OutboxDispatchOptions AdmitDispatchOptions(OutboxDispatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var copied = options with { RouteKeys = options.RouteKeys?.ToArray() };
        if (
            copied.LeaseDuration <= TimeSpan.Zero
            || !MessagingFailureRules.AdmitsRetryDelay(copied.RetryDelay)
        )
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Use a positive lease duration and nonnegative retry delay."
            );

        if (
            copied.RouteKeys is { } routes
            && (routes.Count == 0 || routes.Any(string.IsNullOrWhiteSpace))
        )
            throw new ArgumentException(
                "Route selection must contain only nonblank keys, or be null for all routes.",
                nameof(options)
            );

        return copied;
    }

    /// <summary>Checks an inbox processor's options.</summary>
    /// <param name="options">The default retry delay.</param>
    /// <exception cref="ArgumentOutOfRangeException">The retry delay is negative.</exception>
    public static void AdmitProcessingOptions(InboxProcessingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!MessagingFailureRules.AdmitsRetryDelay(options.RetryDelay))
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Use a nonnegative inbox retry delay."
            );
    }

    /// <summary>Checks a retention call's batch size.</summary>
    /// <param name="batchSize">The most rows to delete.</param>
    /// <exception cref="ArgumentOutOfRangeException">The size is not from 1 through
    /// <see cref="MaximumRetentionBatchSize"/>.</exception>
    public static void AdmitRetentionBatchSize(int batchSize)
    {
        if (batchSize is < 1 or > MaximumRetentionBatchSize)
            throw new ArgumentOutOfRangeException(
                nameof(batchSize),
                $"Use a batch size from 1 through {MaximumRetentionBatchSize}."
            );
    }
}
