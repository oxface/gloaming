using System.Security.Cryptography;
using System.Text.Json;

namespace Gloaming.Messaging;

/// <summary>An admitted dead-letter page query: the page size, the optional failure-code filter and
/// the keyset position a storage package reads after.</summary>
/// <remarks>
/// Storage packages call <see cref="Admit"/> before any database work, read the lane's dead letters
/// in <c>(dead_lettered_at, message_id)</c> order strictly after <see cref="After"/>, at most
/// <see cref="ReadLimit"/> rows, and pass them to <see cref="Page{TItem}"/>. A continuation is
/// opaque text that binds the store kind, the table's schema and name, the lane and the failure-code
/// filter, so a position from another table, lane or filter is rejected before database work. It
/// grants no authority. Each storage package keeps its own SQL for the lane filter, the position
/// predicate and the limit.
/// </remarks>
public sealed class DeadLetterPageRequest
{
    /// <summary>The most items one page returns.</summary>
    public const int MaximumPageSize = 100;

    private const int Version = 1;
    private const int MaximumContinuationLength = 1024;

    private readonly string scope;

    private DeadLetterPageRequest(
        string scope,
        int pageSize,
        string? failureCode,
        (DateTimeOffset DeadLetteredAt, Guid MessageId)? after
    )
    {
        this.scope = scope;
        PageSize = pageSize;
        FailureCode = failureCode;
        After = after;
    }

    /// <summary>The number of items the page returns at most, from 1 through
    /// <see cref="MaximumPageSize"/>.</summary>
    public int PageSize { get; }

    /// <summary>The number of rows to read: one more than <see cref="PageSize"/>, so a continuation is
    /// returned only when another row exists.</summary>
    public int ReadLimit => PageSize + 1;

    /// <summary>The exact failure code to filter on, or null for every code.</summary>
    public string? FailureCode { get; }

    /// <summary>The position of the previous page's last item, which this page starts strictly after,
    /// or null for the first page. Its time is in UTC.</summary>
    public (DateTimeOffset DeadLetteredAt, Guid MessageId)? After { get; }

    /// <summary>Validates one dead-letter query and decodes its continuation, without database
    /// work.</summary>
    /// <param name="store">The kind of store, such as <c>outbox</c> or <c>inbox</c>.</param>
    /// <param name="table">The dead letters' table.</param>
    /// <param name="lane">The exact lane keys, such as the route, or the subscription and producer.</param>
    /// <param name="pageSize">From 1 through <see cref="MaximumPageSize"/>.</param>
    /// <param name="failureCode">An exact code by <see cref="MessagingFailureRules.IsCode"/>, or null.</param>
    /// <param name="after">A continuation from a previous page of the same query, or null.</param>
    /// <returns>The admitted request.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The page size is out of range.</exception>
    /// <exception cref="ArgumentException">The failure code is blank or too long, or the continuation
    /// is malformed or belongs to another store, table, lane or filter.</exception>
    public static DeadLetterPageRequest Admit(
        string store,
        StorageTable table,
        IReadOnlyList<string> lane,
        int pageSize,
        string? failureCode,
        string? after
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(store);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(lane);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, MaximumPageSize);
        if (failureCode is { } code && !MessagingFailureRules.IsCode(code))
            throw new ArgumentException(
                $"Use a nonblank failure code of at most {MessagingFailureRules.MaximumCodeLength} characters.",
                nameof(failureCode)
            );

        string?[] identity = [store, table.Schema, table.Name, .. lane, failureCode];
        string scope = Convert.ToHexString(
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity))
        );
        Cursor? cursor = after is null ? null : Decode(after, scope);
        return new(
            scope,
            pageSize,
            failureCode,
            cursor is null ? null : (cursor.DeadLetteredAt, cursor.MessageId)
        );
    }

    /// <summary>Turns the rows read for this request into one page.</summary>
    /// <typeparam name="TItem">The store's dead-letter item.</typeparam>
    /// <param name="observed">The rows read in order, at most <see cref="ReadLimit"/>.</param>
    /// <param name="position">Reads an item's dead-letter time and message id.</param>
    /// <returns>At most <see cref="PageSize"/> items, and a continuation after the last of them when
    /// another row was read, otherwise null.</returns>
    public (TItem[] Items, string? Continuation) Page<TItem>(
        IReadOnlyList<TItem> observed,
        Func<TItem, (DateTimeOffset DeadLetteredAt, Guid MessageId)> position
    )
    {
        ArgumentNullException.ThrowIfNull(observed);
        ArgumentNullException.ThrowIfNull(position);

        var items = observed.Take(PageSize).ToArray();
        if (observed.Count <= PageSize)
            return (items, null);

        var (deadLetteredAt, messageId) = position(items[^1]);
        string continuation = Convert
            .ToBase64String(
                JsonSerializer.SerializeToUtf8Bytes(
                    new Cursor(Version, scope, deadLetteredAt.ToUniversalTime(), messageId)
                )
            )
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return (items, continuation);
    }

    private static Cursor Decode(string after, string scope)
    {
        if (string.IsNullOrWhiteSpace(after) || after.Length > MaximumContinuationLength)
            throw new ArgumentException(
                "Use a continuation from this exact dead-letter query.",
                nameof(after)
            );

        try
        {
            string base64 = after.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
            var cursor = JsonSerializer.Deserialize<Cursor>(Convert.FromBase64String(base64));
            if (
                cursor is null
                || cursor.Version != Version
                || cursor.Scope != scope
                || cursor.MessageId == Guid.Empty
                || cursor.DeadLetteredAt.Offset != TimeSpan.Zero
            )
                throw new FormatException(
                    "The continuation has an invalid version, scope or position."
                );

            return cursor;
        }
        catch (Exception failure) when (failure is FormatException or JsonException)
        {
            throw new ArgumentException(
                "Use a continuation from this exact dead-letter query.",
                nameof(after),
                failure
            );
        }
    }

    // The continuation's JSON shape; its property names are part of the encoded format.
    private sealed record Cursor(
        int Version,
        string Scope,
        DateTimeOffset DeadLetteredAt,
        Guid MessageId
    );
}
