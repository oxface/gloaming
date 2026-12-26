using System.Collections.ObjectModel;

namespace Gloaming.EventSourcing;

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
