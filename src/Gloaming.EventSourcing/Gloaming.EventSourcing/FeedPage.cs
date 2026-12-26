using System.Text.Json;

namespace Gloaming.EventSourcing;

/// <summary>Retained v1 ordering position in one committed feed. A cursor conveys progress, never
/// authority.</summary>
/// <remarks>
/// A consumer persists <see cref="Value"/> and restores it with <see cref="Parse"/>. The other
/// properties describe the position for the database package that binds it; delivery order is the
/// feed's, so don't compare positions or subtract them to infer lag.
/// </remarks>
public sealed class FeedCursor : IEquatable<FeedCursor>
{
    // Correctness: no feed returns a longer value, so a longer one is refused before it is parsed.
    // Two 512-byte keys can expand sixfold under JSON escaping, then base64 adds 4/3.
    private const int MaxValueLength = 16384;

    private readonly CursorData _data;
    private readonly string? _retained;

    private FeedCursor(CursorData data, string? retained = null)
    {
        _data = data;
        _retained = retained;
    }

    /// <summary>Opaque versioned retained progress value.</summary>
    public string Value =>
        _retained ?? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(_data));

    /// <summary>The identity of the feed this cursor belongs to.</summary>
    public Guid FeedId => _data.FeedId;

    /// <summary>The position of the last delivered event, or of the fence this cursor
    /// passed.</summary>
    public long Position => _data.Position;

    /// <summary>The last delivered event's source name, or null for a fence.</summary>
    public string? Source => _data.Source;

    /// <summary>The last delivered event's stream key as the database's JSON array text, or null
    /// for a fence.</summary>
    public string? StreamKey => _data.Stream;

    /// <summary>The last delivered event's stream version, or zero for a fence.</summary>
    public long Version => _data.Version;

    /// <summary>The last delivered event's event key as the database's JSON array text, or null
    /// for a fence.</summary>
    public string? EventKey => _data.Event;

    /// <summary>Begins before the selected feed's synthetic baseline.</summary>
    /// <param name="feedId">The installed feed's identity.</param>
    /// <exception cref="ArgumentOutOfRangeException">The identity is empty.</exception>
    public static FeedCursor Start(Guid feedId)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(feedId, Guid.Empty);

        return Fence(feedId, 0);
    }

    /// <summary>Restores a previously returned cursor; accepting caller-chosen progress can skip
    /// facts.</summary>
    /// <param name="value">A <see cref="Value"/> the feed returned.</param>
    /// <exception cref="ArgumentException">The value is null, empty or blank.</exception>
    /// <exception cref="FormatException">The value is not a v1 feed cursor.</exception>
    public static FeedCursor Parse(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > MaxValueLength)
            throw new FormatException("Unsupported feed cursor.");

        CursorData? data;
        try
        {
            data = JsonSerializer.Deserialize<CursorData>(Convert.FromBase64String(value));
        }
        catch (JsonException error)
        {
            throw new FormatException("Unsupported feed cursor.", error);
        }

        if (
            data is null
            || data.Protocol != 1
            || data.FeedId == Guid.Empty
            || data.Position < 0
            || (
                data.Source is null
                && (data.Stream is not null || data.Event is not null || data.Version != 0)
            )
            || (
                data.Source is not null
                && (
                    data.Position == 0
                    || data.Version <= 0
                    || !EventFeedLocation.IsIdentifier(data.Source)
                    || !IsArray(data.Stream)
                    || !IsArray(data.Event)
                )
            )
        )
            throw new FormatException("Unsupported feed cursor.");

        return new(data, value);
    }

    /// <inheritdoc />
    public bool Equals(FeedCursor? other) => other is not null && _data == other._data;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is FeedCursor other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => _data.GetHashCode();

    internal static FeedCursor Fence(Guid feed, long position) =>
        new(new(1, feed, position, null, null, 0, null));

    internal static FeedCursor After(Guid feed, FeedEvent item) =>
        new(
            new(
                1,
                feed,
                item.Position,
                item.Source,
                item.StreamKey.GetRawText(),
                item.Version,
                item.EventKey.GetRawText()
            )
        );

    private static bool IsArray(string? key)
    {
        if (key is null)
            return false;

        try
        {
            using var parsed = JsonDocument.Parse(key);
            return parsed.RootElement.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed record CursorData(
        int Protocol,
        Guid FeedId,
        long Position,
        string? Source,
        string? Stream,
        long Version,
        string? Event
    );
}

/// <summary>Bounds returned facts and their stored envelope bytes.</summary>
public sealed class FeedLimits
{
    /// <summary>The largest <see cref="MaxEvents"/> a page accepts.</summary>
    /// <remarks>Policy, not a database limit: a reader that wants more events reads more
    /// pages.</remarks>
    public const int MaxPageEvents = 4096;

    /// <summary>Validates one to 4096 events and at least one byte of stored envelopes.</summary>
    /// <param name="maxEvents">The most events a page returns.</param>
    /// <param name="maxPayloadBytes">The most stored envelope bytes a page returns, which the
    /// reader holds in memory. An event larger than this stops the read, so it must cover the
    /// largest envelope the sources can hold.</param>
    /// <exception cref="ArgumentOutOfRangeException">A bound is outside its range.</exception>
    public FeedLimits(int maxEvents, long maxPayloadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEvents, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEvents, MaxPageEvents);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPayloadBytes, 1);

        MaxEvents = maxEvents;
        MaxPayloadBytes = maxPayloadBytes;
    }

    /// <summary>Maximum returned event count.</summary>
    public int MaxEvents { get; }

    /// <summary>Maximum total envelope bytes: the UTF-8 length of each envelope's JSON text as the
    /// database stores it. Keys and protocol metadata are not counted.</summary>
    public long MaxPayloadBytes { get; }
}

/// <summary>One captured source row; the consumer owns payload names, schemas and readers.</summary>
/// <param name="Position">The retained feed position. On PostgreSQL the rows one source
/// transaction captured share it; on SQLite each row has its own.</param>
/// <param name="Source">The configured source binding name.</param>
/// <param name="StreamKey">The complete stream key as a JSON array in configured column order,
/// each value rendered as in the envelope.</param>
/// <param name="Version">The stream version of the captured row.</param>
/// <param name="EventKey">The complete primary key as a JSON array in declared order, each value
/// rendered as in the envelope.</param>
/// <param name="Envelope">The source's declared columns as one JSON object, each value rendered
/// by its <see cref="EventFeedColumnType"/> the same way on every database.</param>
public sealed record FeedEvent(
    long Position,
    string Source,
    JsonElement StreamKey,
    long Version,
    JsonElement EventKey,
    JsonElement Envelope
)
{
    /// <summary>Names the row without its keys or envelope.</summary>
    /// <returns>The feed position, source name and stream version.</returns>
    public override string ToString() =>
        $"{nameof(FeedEvent)} {{ {nameof(Position)} = {Position}, {nameof(Source)} = {Source}, {nameof(Version)} = {Version} }}";
}

/// <summary>A bounded committed page, retained continuation and observed committed head.</summary>
/// <param name="Events">Committed events after the read cursor in feed order, within the page limits.</param>
/// <param name="Next">The continuation to persist once the page is accepted: after the last event when <paramref name="HasMore"/> is true, otherwise a fence at <paramref name="ObservedHead"/>.</param>
/// <param name="ObservedHead">The committed feed head position in this read's snapshot.</param>
/// <param name="HasMore">Whether the page limits held back an event at or before <paramref name="ObservedHead"/>.</param>
public sealed record FeedPage(
    IReadOnlyList<FeedEvent> Events,
    FeedCursor Next,
    long ObservedHead,
    bool HasMore
);

/// <summary>The first retained event exceeds this read's byte bound; no progress was made.</summary>
public sealed class FeedEventTooLargeException : InvalidOperationException
{
    /// <summary>Reports the event that does not fit the read's byte bound.</summary>
    /// <param name="position">Retained feed position.</param>
    /// <param name="source">Retained source identity.</param>
    /// <param name="eventKey">Complete retained event key as the database's JSON text.</param>
    /// <param name="bytes">Stored envelope bytes the event requires.</param>
    public FeedEventTooLargeException(long position, string source, string eventKey, long bytes)
        : base($"Feed event at position {position} in {source} requires {bytes} JSON bytes.")
    {
        Position = position;
        SourceName = source;
        EventKey = eventKey;
        Bytes = bytes;
    }

    /// <summary>Retained feed position.</summary>
    public long Position { get; }

    /// <summary>Retained source identity.</summary>
    public string SourceName { get; }

    /// <summary>Complete retained event key as the database's JSON text.</summary>
    public string EventKey { get; }

    /// <summary>Stored envelope bytes the event requires.</summary>
    public long Bytes { get; }
}
