using System.Text;

namespace Gloaming.EventSourcing;

/// <summary>One installed committed feed: where its tables live and its permanent identity.</summary>
public sealed class EventFeedLocation
{
    /// <summary>Selects a trusted schema and an immutable nonempty feed identity.</summary>
    /// <param name="schema">The feed tables' schema: a PostgreSQL schema, or on SQLite the name of
    /// the database on the connection (<c>main</c>, or an attached database) that also holds every
    /// source table.</param>
    /// <param name="feedId">The identity retained in the installed head and every cursor.</param>
    /// <exception cref="ArgumentException">The schema is not an identifier the feed accepts.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The identity is empty.</exception>
    public EventFeedLocation(string schema, Guid feedId)
    {
        Identifier(schema, nameof(schema));
        ArgumentOutOfRangeException.ThrowIfEqual(feedId, Guid.Empty);

        Schema = schema;
        FeedId = feedId;
    }

    /// <summary>Consumer-created trusted schema or database name.</summary>
    public string Schema { get; }

    /// <summary>Immutable identity retained in the installed head and every cursor.</summary>
    public Guid FeedId { get; }

    // Correctness on PostgreSQL, which truncates a longer identifier. It applies to every feed, so
    // that one declaration fits each database.
    private const int MaxIdentifierBytes = 63;

    internal static bool IsIdentifier(string value) =>
        !string.IsNullOrWhiteSpace(value)
        && Encoding.UTF8.GetByteCount(value) <= MaxIdentifierBytes
        && (char.IsAsciiLetter(value[0]) || value[0] == '_')
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    internal static void Identifier(string value, string paramName)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);

        if (!IsIdentifier(value))
            throw new ArgumentException(
                "Use a nonblank identifier of at most 63 ASCII letters, digits or underscores, starting with a letter or underscore.",
                paramName
            );
    }
}
