using System.Diagnostics.CodeAnalysis;
using Gloaming.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging;

/// <summary>
/// The rules every outbox and inbox store applies before it touches the database: route,
/// subscription and producer keys, dispatcher options, the batch sizes of dispatch, processing and
/// retention, one registration per service, and one table per store for the outbox, for the inbox and for
/// the due intents.
/// </summary>
/// <remarks>
/// <see cref="StorageAuthoring.OutboxDispatcher{TStore}"/> applies the option rules when it is
/// constructed, and each database package's registration applies them too, so invalid options fail
/// at registration. The rules never call back into storage; each store keeps its own SQL, locking
/// and type mapping.
/// <see cref="MessagingFailureRules"/> holds the rules for recorded failures and
/// <see cref="StorageAuthoring.DeadLetterPageRequest"/> those for dead-letter queries.
/// </remarks>
public static class MessagingStorageRules
{
    /// <summary>The largest batch one retention call deletes.</summary>
    public const int MaxRetentionBatchSize = 1000;

    /// <summary>The most messages that one dispatch claims.</summary>
    public const int MaxDispatchBatchSize = 1000;

    /// <summary>The most deliveries that one processing step locks.</summary>
    /// <remarks>Its handlers run one after another in one transaction, which keeps every row they
    /// lock until the commit.</remarks>
    public const int MaxProcessingBatchSize = 100;

    /// <summary>The longest lease of an outbox dispatcher.</summary>
    /// <remarks>It limits <see cref="OutboxDispatchOptions.LeaseDuration"/>: a dispatcher and its
    /// registration refuse a longer lease. The publication deadline of every admitted lease is within
    /// what a .NET timer takes.</remarks>
    public static readonly TimeSpan MaxLeaseDuration = TimeSpan.FromDays(30);

    /// <summary>Checks a dispatcher's options.</summary>
    /// <param name="options">The lease, the default retry delay and the routes to claim.</param>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or is longer than
    /// <see cref="MaxLeaseDuration"/>, or the retry delay is negative.</exception>
    /// <exception cref="ArgumentException">The routes are neither <see cref="OutboxRoutes.Every"/> nor
    /// <see cref="OutboxRoutes.Only"/>.</exception>
    public static void AdmitDispatchOptions(OutboxDispatchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (
            options.LeaseDuration <= TimeSpan.Zero
            || options.LeaseDuration > MaxLeaseDuration
            || !MessagingFailureRules.AdmitsRetryDelay(options.RetryDelay)
        )
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"Use a positive lease duration of at most {MaxLeaseDuration.Days} days and a nonnegative retry delay."
            );

        // A record can be derived through its copy constructor, so another assembly can add a case.
        if (options.Routes is not (OutboxRoutes.Every or OutboxRoutes.Only))
            throw new ArgumentException(
                "Select every route or name the routes to claim.",
                nameof(options)
            );
    }

    /// <summary>Checks a key, such as a route, subscription, producer or scope key, before any
    /// database work.</summary>
    /// <param name="key">The key.</param>
    /// <param name="paramName">The caller's parameter name, reported as
    /// <see cref="ArgumentException.ParamName"/>.</param>
    /// <remarks>
    /// A key is nonblank text that <see cref="TextAdmission"/> admits (at most 256 UTF-16 code
    /// units, no NUL and no unpaired surrogate), that holds no character below U+0020, such as a
    /// tab or a line break, and that doesn't end in a space. The last two rules exist because SQL
    /// Server compares text of different length as if spaces followed the shorter one. So
    /// <c>orders</c> and <c>orders </c> would name one lane there and two elsewhere. And a key that
    /// continues another with a character below U+0020 would sort before it there, but after it in
    /// ordinal order. With both rules, ordinal order is the order in which SQL Server keeps the
    /// keys. Every store applies this rule to every key it is given, and the envelopes apply it to
    /// their route and producer keys, so one key means the same lane on every database.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is blank, longer than 256
    /// UTF-16 code units, contains a character below U+0020 or an unpaired surrogate, or ends in a
    /// space.</exception>
    public static void AdmitKey([NotNull] string? key, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key, paramName);
        TextAdmission.Admit(key, paramName);
        if (key.AsSpan().ContainsAnyInRange('\0', '\u001f'))
            throw new ArgumentException(
                "Keys cannot contain a character below U+0020, such as a tab or a line break.",
                paramName
            );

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

    /// <summary>Checks that the outbox roles of one store name one table, and records the table for the
    /// roles registered after this one.</summary>
    /// <remarks>The outbox roles are the outbox, its dispatcher, its dead letters, its backlog, its
    /// retention and the due intents, which release into the outbox table. With two tables under one
    /// store key, messages would be stored in one that nothing reads. A storage package calls this when
    /// it registers one of the roles, always with the same comparer, because the roles of one store are
    /// on one database.</remarks>
    /// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The table that the role names.</param>
    /// <param name="nameComparer">Decides as the database does whether two names of a schema, or of a
    /// table, are one.</param>
    /// <exception cref="ArgumentNullException">An argument is null; nothing is recorded.</exception>
    /// <exception cref="InvalidOperationException">An outbox role of <typeparamref name="TStore"/> is
    /// registered with another table; the message names the store key and both tables, with
    /// the schema and the name of each in quotes.</exception>
    public static void BindOutboxTable<TStore>(
        IServiceCollection services,
        StorageTable table,
        IEqualityComparer<string> nameComparer
    ) => BindTable<TStore>(services, "outbox", table, nameComparer);

    /// <summary>Checks that the inbox roles of one store name one table, and records the table for the
    /// roles registered after this one.</summary>
    /// <remarks>The inbox roles are the inbox, its processor, its dead letters, its backlog and its
    /// retention. With two tables under one store key, messages would be stored in one that nothing
    /// reads. A storage package calls this when it registers one of the roles, always with the same
    /// comparer, because the roles of one store are on one database.</remarks>
    /// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The table that the role names.</param>
    /// <param name="nameComparer">Decides as the database does whether two names of a schema, or of a
    /// table, are one.</param>
    /// <exception cref="ArgumentNullException">An argument is null; nothing is recorded.</exception>
    /// <exception cref="InvalidOperationException">An inbox role of <typeparamref name="TStore"/> is
    /// registered with another table; the message names the store key and both tables, with
    /// the schema and the name of each in quotes.</exception>
    public static void BindInboxTable<TStore>(
        IServiceCollection services,
        StorageTable table,
        IEqualityComparer<string> nameComparer
    ) => BindTable<TStore>(services, "inbox", table, nameComparer);

    /// <summary>Checks that the due-intent roles of one store name one table, and records the table for
    /// the roles registered after this one.</summary>
    /// <remarks>The due-intent roles are the due intents, their backlog and their retention. With two
    /// tables under one store key, a backlog would be read from a table that nothing stages into. The
    /// due intents also name the outbox table that they release into: it is checked and recorded as
    /// <see cref="BindOutboxTable"/> does, and when either table is refused, neither is recorded. A
    /// storage package calls this when it registers one of the roles, always with the same comparer,
    /// because the roles of one store are on one database.</remarks>
    /// <typeparam name="TStore">The key naming the module's registration.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="table">The due-intent table that the role names.</param>
    /// <param name="nameComparer">Decides as the database does whether two names of a schema, or of a
    /// table, are one.</param>
    /// <param name="outbox">The outbox table that the role names too, or null when it names
    /// none.</param>
    /// <exception cref="ArgumentNullException">An argument other than <paramref name="outbox"/> is null;
    /// nothing is recorded.</exception>
    /// <exception cref="InvalidOperationException">A due-intent role of <typeparamref name="TStore"/> is
    /// registered with another table, or an outbox role with another table than
    /// <paramref name="outbox"/>; the message names the store key and both tables, with the schema and
    /// the name of each in quotes.</exception>
    public static void BindDueIntentTable<TStore>(
        IServiceCollection services,
        StorageTable table,
        IEqualityComparer<string> nameComparer,
        StorageTable? outbox = null
    )
    {
        if (outbox is not null)
            AdmitTable<TStore>(services, "outbox", outbox, nameComparer);

        BindTable<TStore>(services, "due-intent store", table, nameComparer);
        if (outbox is not null)
            BindTable<TStore>(services, "outbox", outbox, nameComparer);
    }

    private static void BindTable<TStore>(
        IServiceCollection services,
        string family,
        StorageTable table,
        IEqualityComparer<string> nameComparer
    )
    {
        if (AdmitTable<TStore>(services, family, table, nameComparer))
            services.AddKeyedSingleton<StoreTable>(typeof(TStore), new StoreTable(family, table));
    }

    // Refuses another table than the family's, and returns whether the family has none yet.
    private static bool AdmitTable<TStore>(
        IServiceCollection services,
        string family,
        StorageTable table,
        IEqualityComparer<string> nameComparer
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(nameComparer);

        var bound = services
            .Where(item =>
                item.ServiceType == typeof(StoreTable) && Equals(item.ServiceKey, typeof(TStore))
            )
            .Select(item => (StoreTable)item.KeyedImplementationInstance!)
            .FirstOrDefault(item => item.Family == family);
        if (bound is null)
            return true;

        if (
            !nameComparer.Equals(bound.Table.Schema, table.Schema)
            || !nameComparer.Equals(bound.Table.Name, table.Name)
        )
            throw new InvalidOperationException(
                $"The {family} of {typeof(TStore)} is registered with the table {Quoted(bound.Table)} and cannot also use {Quoted(table)}; name one table, or use a second store key."
            );

        return false;
    }

    // A period can be part of a name, so StorageTable.ToString can write two tables alike.
    private static string Quoted(StorageTable table)
    {
        return $"{Quote(table.Schema)}.{Quote(table.Name)}";

        static string Quote(string name) =>
            $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    /// <summary>Checks a dispatch's batch size.</summary>
    /// <param name="batchSize">The most messages to claim.</param>
    /// <exception cref="ArgumentOutOfRangeException">The size is not from 1 through
    /// <see cref="MaxDispatchBatchSize"/>.</exception>
    public static void AdmitDispatchBatchSize(int batchSize)
    {
        if (batchSize is < 1 or > MaxDispatchBatchSize)
            throw new ArgumentOutOfRangeException(
                nameof(batchSize),
                $"Use a batch size from 1 through {MaxDispatchBatchSize}."
            );
    }

    /// <summary>Checks a processing step's batch size.</summary>
    /// <param name="batchSize">The most deliveries to lock.</param>
    /// <exception cref="ArgumentOutOfRangeException">The size is not from 1 through
    /// <see cref="MaxProcessingBatchSize"/>.</exception>
    public static void AdmitProcessingBatchSize(int batchSize)
    {
        if (batchSize is < 1 or > MaxProcessingBatchSize)
            throw new ArgumentOutOfRangeException(
                nameof(batchSize),
                $"Use a batch size from 1 through {MaxProcessingBatchSize}."
            );
    }

    /// <summary>Checks a retention call's batch size.</summary>
    /// <param name="batchSize">The most rows to delete.</param>
    /// <exception cref="ArgumentOutOfRangeException">The size is not from 1 through
    /// <see cref="MaxRetentionBatchSize"/>.</exception>
    public static void AdmitRetentionBatchSize(int batchSize)
    {
        if (batchSize is < 1 or > MaxRetentionBatchSize)
            throw new ArgumentOutOfRangeException(
                nameof(batchSize),
                $"Use a batch size from 1 through {MaxRetentionBatchSize}."
            );
    }

    // Zero or less would put the cutoff at or after the present, where every finished row is eligible.
    internal static void AdmitRetentionPeriod(TimeSpan period, string paramName) =>
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(period, TimeSpan.Zero, paramName);
}
