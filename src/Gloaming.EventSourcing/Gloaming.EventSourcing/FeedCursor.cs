using System.Text.Json;

namespace Gloaming.EventSourcing;

/// <summary>A position in one committed feed, up to which events have been delivered.</summary>
/// <remarks>
/// <para>A cursor records progress and grants no authority. It follows either a delivered event or
/// a fence: a head position through which no event is left.</para>
/// <para>A consumer persists <see cref="Value"/> and restores it with <see cref="Parse"/>. The
/// other properties describe the position for the database package that reads from it; delivery
/// order is the feed's, so don't compare positions or subtract them to infer lag.</para>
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

    /// <summary>The cursor as an opaque, versioned string to store and to pass to
    /// <see cref="Parse"/>.</summary>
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

    /// <summary>Returns the cursor before every event of a feed, those copied at installation
    /// included.</summary>
    /// <param name="feedId">The installed feed's identity.</param>
    /// <returns>A cursor at position zero, with no source.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The identity is empty.</exception>
    public static FeedCursor Start(Guid feedId)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(feedId, Guid.Empty);

        return Fence(feedId, 0);
    }

    /// <summary>Restores a cursor from its <see cref="Value"/>.</summary>
    /// <remarks>Pass only a value that a feed returned: a caller-chosen position can skip
    /// events.</remarks>
    /// <param name="value">A <see cref="Value"/> that a feed returned.</param>
    /// <returns>A cursor whose <see cref="Value"/> is <paramref name="value"/>.</returns>
    /// <exception cref="ArgumentException">The value is null, empty or blank.</exception>
    /// <exception cref="FormatException">The value is not a version 1 feed cursor.</exception>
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
