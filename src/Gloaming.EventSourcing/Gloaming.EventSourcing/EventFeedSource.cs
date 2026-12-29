using System.Collections.ObjectModel;

namespace Gloaming.EventSourcing;

/// <summary>One append-only table that a feed captures, with its captured columns and
/// keys.</summary>
/// <remarks>The stream and event keys contain every column that separates one owner's rows from
/// another's.</remarks>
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

    /// <summary>The most bytes one stream or event key holds.</summary>
    /// <remarks>Each package's schema script applies it to the key as its database stores it.
    /// PostgreSQL needs it, because its feed indexes both keys and it refuses an index entry above
    /// 2,704 bytes. For SQLite it is policy, so that a source's keys fit about the same on
    /// both.</remarks>
    public const int MaxKeyBytes = 512;

    /// <summary>Declares one source table's captured columns, keys and version column.</summary>
    /// <remarks>The lists are copied. Installation verifies the declaration against the
    /// table.</remarks>
    /// <param name="name">The source's name, compared ordinally, which every captured entry
    /// holds.</param>
    /// <param name="schema">The source table's schema, or on SQLite its database name.</param>
    /// <param name="table">The append-only source table.</param>
    /// <param name="columns">The columns each envelope holds, one to 32 distinct names.</param>
    /// <param name="streamKeyColumns">The complete stream key in order, ownership columns included,
    /// one to eight columns.</param>
    /// <param name="versionColumn">The column that holds the positive integer stream
    /// version.</param>
    /// <param name="eventKeyColumns">The complete primary-key columns in primary-key order, one to
    /// eight.</param>
    /// <exception cref="ArgumentException">An identifier is invalid, a column list is empty, too
    /// long or repeats a name, or a key or version column is not a declared column of a text, UUID
    /// or integer type (integer for the version).</exception>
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

    /// <summary>The source's name, compared ordinally, which every captured entry holds.</summary>
    public string Name { get; }

    /// <summary>The source table's schema or database name.</summary>
    public string Schema { get; }

    /// <summary>The append-only source table.</summary>
    public string Table { get; }

    /// <summary>The columns each envelope holds, in declared order.</summary>
    public IReadOnlyList<EventFeedColumn> Columns { get; }

    /// <summary>The complete stream key in order, ownership columns included.</summary>
    public IReadOnlyList<string> StreamKeyColumns { get; }

    /// <summary>The column that holds the positive integer stream version.</summary>
    public string VersionColumn { get; }

    /// <summary>The complete primary-key columns in primary-key order.</summary>
    public IReadOnlyList<string> EventKeyColumns { get; }

    /// <summary>Tells whether a captured column must be nonnullable: a column of either key, or the
    /// version.</summary>
    /// <remarks>Each package's schema script calls it to check the source table.</remarks>
    /// <param name="column">The name of a column in <see cref="Columns"/>, compared
    /// ordinally.</param>
    /// <returns>True for a column of the stream key or the event key and for the version
    /// column.</returns>
    public bool RequiresValue(string column) =>
        StreamKeyColumns.Contains(column)
        || EventKeyColumns.Contains(column)
        || VersionColumn == column;

    /// <summary>Refuses a source selection that no database package installs.</summary>
    /// <remarks>Each package's schema script calls it; installation verifies the rest against the
    /// database.</remarks>
    /// <param name="sources">One to <see cref="MaxSources"/> sources with distinct names and
    /// tables.</param>
    /// <exception cref="ArgumentException">The selection is empty, too large, holds a null source
    /// or repeats a name or table.</exception>
    public static void ValidateSelection(IReadOnlyList<EventFeedSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Any(source => source is null))
            throw new ArgumentException("A feed source is null.", nameof(sources));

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
