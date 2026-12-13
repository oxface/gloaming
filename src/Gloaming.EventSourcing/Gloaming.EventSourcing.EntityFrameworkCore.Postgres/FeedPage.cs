using System.Text.Json;

namespace Gloaming.EventSourcing.EntityFrameworkCore.Postgres;

/// <summary>Retained v1 ordering position. A cursor conveys progress, never authority.</summary>
public sealed class FeedCursor : IEquatable<FeedCursor>
{
    private readonly string? retained;

    private FeedCursor(CursorData data, string? retained = null)
    {
        Data = data;
        this.retained = retained;
    }

    internal CursorData Data { get; }

    /// <summary>Opaque versioned retained progress value.</summary>
    public string Value =>
        retained ?? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(Data));

    /// <summary>Begins before the selected feed's synthetic baseline.</summary>
    public static FeedCursor Start(Guid feedId)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(feedId, Guid.Empty);

        return Fence(feedId, 0);
    }

    /// <summary>Restores a previously returned cursor; accepting caller-chosen progress can skip facts.</summary>
    public static FeedCursor Parse(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        // Two native 512-byte keys can expand sixfold under JSON escaping, then base64 adds 4/3.
        if (value.Length > 16384)
            throw new ArgumentException("Invalid feed cursor length.", nameof(value));

        var data = JsonSerializer.Deserialize<CursorData>(Convert.FromBase64String(value))
            ?? throw new ArgumentException("Missing feed cursor.", nameof(value));
        if (
            data.Protocol != 1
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
                    || data.Stream is null
                    || data.Event is null
                )
            )
        )
            throw new ArgumentException("Unsupported feed cursor.", nameof(value));

        if (data.Source is not null)
        {
            EventFeedLocation.Identifier(data.Source, nameof(value));

            using var stream = JsonDocument.Parse(data.Stream!);
            using var key = JsonDocument.Parse(data.Event!);
            if (
                stream.RootElement.ValueKind != JsonValueKind.Array
                || key.RootElement.ValueKind != JsonValueKind.Array
            )
                throw new ArgumentException("Invalid retained feed key.", nameof(value));
        }

        return new(data, value);
    }

    /// <inheritdoc />
    public bool Equals(FeedCursor? other) => other is not null && Data == other.Data;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is FeedCursor other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Data.GetHashCode();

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

    internal sealed record CursorData(
        int Protocol,
        Guid FeedId,
        long Position,
        string? Source,
        string? Stream,
        long Version,
        string? Event
    );
}

/// <summary>Bounds returned facts and their native UTF-8 JSONB envelope representation.</summary>
public sealed class FeedLimits
{
    /// <summary>Validates one to 4096 events and one byte to 16 MiB of native JSON envelope output.</summary>
    public FeedLimits(int maxEvents, long maxPayloadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEvents, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEvents, 4096);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPayloadBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPayloadBytes, 16 * 1024 * 1024);

        MaxEvents = maxEvents;
        MaxPayloadBytes = maxPayloadBytes;
    }

    /// <summary>Maximum returned event count.</summary>
    public int MaxEvents { get; }

    /// <summary>Maximum total UTF-8 JSONB envelope bytes, excluding keys/protocol metadata.</summary>
    public long MaxPayloadBytes { get; }
}

/// <summary>Immutable native source-row copy; the consumer owns payload names, schemas and readers.</summary>
/// <param name="Position">The retained feed position; rows captured in one source transaction share it.</param>
/// <param name="Source">The configured source binding name.</param>
/// <param name="StreamKey">The complete native stream key as a JSON array in configured column order.</param>
/// <param name="Version">The native stream version of the captured row.</param>
/// <param name="EventKey">The complete native primary key as a JSON array in declared order.</param>
/// <param name="Envelope">The entire captured source row as JSON.</param>
public sealed record FeedEvent(
    long Position,
    string Source,
    JsonElement StreamKey,
    long Version,
    JsonElement EventKey,
    JsonElement Envelope
);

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

/// <summary>The first retained event exceeds this turn's byte bound; no progress was made.</summary>
/// <param name="position">Retained transaction position.</param>
/// <param name="source">Retained source identity.</param>
/// <param name="eventKey">Complete retained event key as native JSON.</param>
/// <param name="bytes">Required native UTF-8 JSON envelope bytes.</param>
public sealed class FeedEventTooLargeException(
    long position,
    string source,
    string eventKey,
    long bytes
)
    : InvalidOperationException(
        $"Feed event at position {position} in {source} requires {bytes} JSON bytes."
    )
{
    /// <summary>Retained transaction position.</summary>
    public long Position { get; } = position;

    /// <summary>Retained source identity.</summary>
    public string SourceName { get; } = source;

    /// <summary>Complete retained event key as native JSON.</summary>
    public string EventKey { get; } = eventKey;

    /// <summary>Required native UTF-8 JSON envelope bytes.</summary>
    public long Bytes { get; } = bytes;
}
