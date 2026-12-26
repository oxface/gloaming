namespace Gloaming.EventSourcing;

/// <summary>How a captured column's value is rendered in the envelope and keys.</summary>
/// <remarks>The rendering is the same on every database, so a reducer reads one envelope wherever
/// the feed runs.</remarks>
public enum EventFeedColumnType
{
    /// <summary>Text, rendered as a JSON string.</summary>
    Text = 1,

    /// <summary>A 64-bit signed integer, rendered as a JSON number.</summary>
    WholeNumber = 2,

    /// <summary>A UUID, rendered as a JSON string in lower-case hyphenated form.</summary>
    Uuid = 3,

    /// <summary>An instant, rendered as a JSON string in UTC with six fractional digits, such as
    /// <c>2026-12-20T01:02:03.123456Z</c>; finer digits are truncated.</summary>
    Timestamp = 4,

    /// <summary>A JSON document, embedded as its JSON value.</summary>
    /// <remarks>Each database may normalize the document's whitespace, member order and number
    /// spelling, never its value.</remarks>
    Json = 5,
}
