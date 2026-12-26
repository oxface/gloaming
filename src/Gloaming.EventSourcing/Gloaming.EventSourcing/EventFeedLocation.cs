using System.Text;

namespace Gloaming.EventSourcing;

/// <summary>One installed committed feed: where its tables are and its permanent
/// identity.</summary>
public sealed class EventFeedLocation
{
    /// <summary>Names the schema that holds a feed's tables and the feed's identity.</summary>
    /// <param name="schema">The feed tables' schema, which the consumer creates: a PostgreSQL
    /// schema, or on SQLite the name of the database on the connection (<c>main</c>, or an attached
    /// database) that also holds every source table.</param>
    /// <param name="feedId">The identity that the installed head row and every cursor hold.</param>
    /// <exception cref="ArgumentException">The schema is not an identifier the feed accepts: at
    /// most 63 ASCII letters, digits or underscores, starting with a letter or
    /// underscore.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The identity is empty.</exception>
    public EventFeedLocation(string schema, Guid feedId)
    {
        Identifier(schema, nameof(schema));
        ArgumentOutOfRangeException.ThrowIfEqual(feedId, Guid.Empty);

        Schema = schema;
        FeedId = feedId;
    }

    /// <summary>The schema, or on SQLite the database name, that holds the feed's tables.</summary>
    public string Schema { get; }

    /// <summary>The feed's permanent identity, which its head row and every cursor hold.</summary>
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
