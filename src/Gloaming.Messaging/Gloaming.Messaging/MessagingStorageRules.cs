using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Gloaming.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging;

/// <summary>
/// The rules every outbox and inbox store applies before it touches the database: route,
/// subscription and producer keys, dispatcher and processor options, retention batch sizes and
/// one registration per service.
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
    /// <exception cref="ArgumentException">The route selection is empty or holds a key that
    /// <see cref="AdmitKey"/> refuses.</exception>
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

        if (copied.RouteKeys is { } routes)
        {
            if (routes.Count == 0)
                throw new ArgumentException(
                    "Route selection must contain at least one key, or be null for all routes.",
                    nameof(options)
                );

            foreach (string? route in routes)
            {
                if (route is null)
                    throw new ArgumentException(
                        "Route selection cannot contain a null key.",
                        nameof(options)
                    );

                AdmitKey(route, nameof(options));
            }
        }

        return copied;
    }

    /// <summary>Checks a key, such as a route, subscription, producer or scope key, before any
    /// database work.</summary>
    /// <param name="key">The key.</param>
    /// <param name="paramName">The caller's parameter name, reported as
    /// <see cref="ArgumentException.ParamName"/>.</param>
    /// <remarks>
    /// A key is nonblank text that <see cref="TextAdmission"/> admits (at most 256 UTF-16 code
    /// units, no NUL and no unpaired surrogate) and that doesn't end in a space. SQL Server's
    /// <c>=</c> ignores trailing spaces under every collation, so <c>orders</c> and
    /// <c>orders </c> would otherwise name one lane there and two elsewhere. Every store applies
    /// this rule to every key it is given, and the envelopes apply it to their route and producer
    /// keys, so one key means the same lane on every database.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is blank, longer than 256
    /// UTF-16 code units, contains NUL or an unpaired surrogate, or ends in a space.</exception>
    public static void AdmitKey([NotNull] string? key, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key, paramName);
        TextAdmission.Admit(key, paramName);
        RefuseTrailingSpace(key, paramName);
    }

    // SQL Server's = pads the shorter operand with spaces, so text that differs only in trailing
    // spaces compares equal there.
    internal static void RefuseTrailingSpace(string text, string paramName)
    {
        if (text[^1] == ' ')
            throw new ArgumentException("Keys and failure codes cannot end in a space.", paramName);
    }

    // The caller's instants are stored exactly on every database, so they are UTC at the coarsest
    // stored precision, whole microseconds.
    internal static void AdmitInstant(DateTimeOffset instant, string paramName)
    {
        if (instant.Offset != TimeSpan.Zero || instant.Ticks % TimeSpan.TicksPerMicrosecond != 0)
            throw new ArgumentException("Use a UTC instant at whole microseconds.", paramName);
    }

    // SqlClient and Microsoft.Data.Sqlite clear the connection of an ended transaction; Npgsql
    // keeps it and refuses the command itself.
    internal static DbConnection Connection(DbTransaction transaction) =>
        transaction.Connection
        ?? throw new InvalidOperationException("The caller's transaction has ended.");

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

    /// <summary>Checks that a service is not registered yet, before a registration method adds
    /// it.</summary>
    /// <remarks>
    /// A second call is refused whether or not its arguments differ. Dropping it would hide a mistake
    /// such as a wrong table name, and replacing the first would do the same.
    /// </remarks>
    /// <typeparam name="TService">The service type to add, closed over the store key, which the
    /// refusal names.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <exception cref="InvalidOperationException"><typeparamref name="TService"/> is already
    /// registered.</exception>
    public static void AdmitRegistration<TService>(IServiceCollection services) =>
        AdmitRegistration<TService>(services, null);

    // An inbox handler is one service per subscription key.
    internal static void AdmitRegistration<TService>(
        IServiceCollection services,
        string? serviceKey
    )
    {
        ArgumentNullException.ThrowIfNull(services);

        if (
            services.Any(item =>
                item.ServiceType == typeof(TService) && Equals(item.ServiceKey, serviceKey)
            )
        )
            throw new InvalidOperationException(
                serviceKey is null
                    ? $"{typeof(TService)} is already registered; register it once."
                    : $"{typeof(TService)} is already registered for '{serviceKey}'; register it once."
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
