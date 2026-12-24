using System.Collections.ObjectModel;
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

/// <summary>How a captured column's value is rendered in the envelope and keys. The rendering is
/// the same on every database, so a reducer reads one envelope wherever the feed runs.</summary>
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

    /// <summary>A JSON document, embedded as its JSON value. Each database may normalize the
    /// document's whitespace, member order and number spelling, never its value.</summary>
    Json = 5,
}

/// <summary>One source column the feed captures into each event's envelope.</summary>
public sealed class EventFeedColumn
{
    /// <summary>Declares a captured column and how its value is rendered.</summary>
    /// <param name="name">The source column, also the envelope member name.</param>
    /// <param name="type">The value's rendering; installation checks it against the column.</param>
    /// <exception cref="ArgumentException">The name is not an identifier the feed accepts.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The type is not defined.</exception>
    public EventFeedColumn(string name, EventFeedColumnType type)
    {
        EventFeedLocation.Identifier(name, nameof(name));
        if (!Enum.IsDefined(type))
            throw new ArgumentOutOfRangeException(nameof(type));

        Name = name;
        Type = type;
    }

    /// <summary>The source column and envelope member name.</summary>
    public string Name { get; }

    /// <summary>How the value is rendered.</summary>
    public EventFeedColumnType Type { get; }
}

/// <summary>Explicit append-only source binding. Keys contain every ownership component.</summary>
public sealed class EventFeedSource
{
    /// <summary>The most columns one source declares.</summary>
    /// <remarks>Policy, the same on every database. PostgreSQL itself allows 50, because its feed
    /// passes each name and value to one function, which takes at most 100 arguments.</remarks>
    public const int MaxColumns = 32;

    /// <summary>The most columns one stream or event key holds.</summary>
    /// <remarks>Policy, not a database limit. The rendered key's size has its own
    /// limit.</remarks>
    public const int MaxKeyColumns = 8;

    /// <summary>The most sources one feed captures.</summary>
    /// <remarks>Policy, not a database limit.</remarks>
    public const int MaxSources = 32;

    /// <summary>Freezes an ordinary table's captured columns and keys; installation verifies
    /// them against the table.</summary>
    /// <param name="name">Stable ordinal source identity retained in captured entries.</param>
    /// <param name="schema">The source table's schema, or on SQLite its database name.</param>
    /// <param name="table">The ordinary append-only source table.</param>
    /// <param name="columns">The columns each envelope holds, one to 32 distinct names.</param>
    /// <param name="streamKeyColumns">The complete ordered stream key, including ownership
    /// columns.</param>
    /// <param name="versionColumn">The positive integer stream version column.</param>
    /// <param name="eventKeyColumns">The complete primary-key columns in primary-key order.</param>
    /// <exception cref="ArgumentException">An identifier is invalid, a column list is empty, too
    /// long or repeats a name, or a key or version column is not a declared column of a text,
    /// UUID or integer type (integer for the version).</exception>
    public EventFeedSource(
        string name,
        string schema,
        string table,
        IEnumerable<EventFeedColumn> columns,
        IEnumerable<string> streamKeyColumns,
        string versionColumn,
        IEnumerable<string> eventKeyColumns
    )
    {
        EventFeedLocation.Identifier(name, nameof(name));
        EventFeedLocation.Identifier(schema, nameof(schema));
        EventFeedLocation.Identifier(table, nameof(table));
        EventFeedLocation.Identifier(versionColumn, nameof(versionColumn));
        ArgumentNullException.ThrowIfNull(columns);

        EventFeedColumn[] declared = columns.ToArray();
        if (
            declared.Length is < 1 or > MaxColumns
            || declared.Any(column => column is null)
            || declared.Select(column => column.Name).Distinct(StringComparer.Ordinal).Count()
                != declared.Length
        )
            throw new ArgumentException(
                "Declare one to 32 distinct source columns.",
                nameof(columns)
            );

        Name = name;
        Schema = schema;
        Table = table;
        Columns = Array.AsReadOnly(declared);
        StreamKeyColumns = Keys(streamKeyColumns, declared, nameof(streamKeyColumns));
        if (
            declared.SingleOrDefault(column => column.Name == versionColumn)?.Type
            != EventFeedColumnType.WholeNumber
        )
            throw new ArgumentException(
                "Declare the version column as an integer source column.",
                nameof(versionColumn)
            );

        VersionColumn = versionColumn;
        EventKeyColumns = Keys(eventKeyColumns, declared, nameof(eventKeyColumns));
    }

    /// <summary>Stable ordinal source identity retained in captured entries.</summary>
    public string Name { get; }

    /// <summary>The source table's schema or database name.</summary>
    public string Schema { get; }

    /// <summary>The ordinary append-only source table.</summary>
    public string Table { get; }

    /// <summary>The columns each envelope holds, in declared order.</summary>
    public IReadOnlyList<EventFeedColumn> Columns { get; }

    /// <summary>Complete ordered stream key, including ownership columns.</summary>
    public IReadOnlyList<string> StreamKeyColumns { get; }

    /// <summary>Positive integer stream version column.</summary>
    public string VersionColumn { get; }

    /// <summary>Complete primary-key columns in primary-key order.</summary>
    public IReadOnlyList<string> EventKeyColumns { get; }

    /// <summary>Refuses a source selection that no database package installs.</summary>
    /// <remarks>Each package's schema script calls it; installation verifies the rest against the
    /// database.</remarks>
    /// <param name="sources">One to <see cref="MaxSources"/> sources with distinct names and
    /// tables.</param>
    /// <exception cref="ArgumentException">The selection is empty, too large or repeats a name or
    /// table.</exception>
    public static void ValidateSelection(IReadOnlyList<EventFeedSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);

        if (
            sources.Count is < 1 or > MaxSources
            || sources.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != sources.Count
            || sources.Select(x => (x.Schema, x.Table)).Distinct().Count() != sources.Count
        )
            throw new ArgumentException("Select one to 32 distinct source names and tables.");
    }

    private static ReadOnlyCollection<string> Keys(
        IEnumerable<string> columns,
        EventFeedColumn[] declared,
        string paramName
    )
    {
        ArgumentNullException.ThrowIfNull(columns, paramName);

        string[] copy = columns.ToArray();
        if (
            copy.Length is < 1 or > MaxKeyColumns
            || copy.Distinct(StringComparer.Ordinal).Count() != copy.Length
        )
            throw new ArgumentException("Use one to eight distinct key columns.", paramName);

        foreach (string column in copy)
        {
            EventFeedLocation.Identifier(column, paramName);
            if (
                declared.SingleOrDefault(candidate => candidate.Name == column)?.Type
                is not (
                    EventFeedColumnType.Text
                    or EventFeedColumnType.Uuid
                    or EventFeedColumnType.WholeNumber
                )
            )
                throw new ArgumentException(
                    "Declare each key column as a text, UUID or integer source column.",
                    paramName
                );
        }

        return Array.AsReadOnly(copy);
    }
}
