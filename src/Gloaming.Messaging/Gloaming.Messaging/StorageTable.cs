namespace Gloaming.Messaging;

/// <summary>The schema-qualified name of one provided Messaging table, such as an outbox or inbox.</summary>
/// <remarks>
/// A storage package binds its operations to a table identity instead of reading it from an EF model.
/// The names are kept exactly as given: each database package quotes them with its own rule and may
/// reject names its database cannot hold, such as PostgreSQL identifiers longer than 63 UTF-8 bytes.
/// </remarks>
public sealed record StorageTable
{
    /// <summary>Validates the names without contacting a database.</summary>
    /// <param name="schema">The table's schema; nonblank and without NUL.</param>
    /// <param name="name">The table's name; nonblank and without NUL.</param>
    /// <exception cref="ArgumentException">A name is null, blank or contains NUL.</exception>
    public StorageTable(string schema, string name)
    {
        Validate(schema, nameof(schema));
        Validate(name, nameof(name));

        Schema = schema;
        Name = name;
    }

    /// <summary>The table's schema, unquoted.</summary>
    public string Schema { get; }

    /// <summary>The table's name, unquoted.</summary>
    public string Name { get; }

    /// <summary>The unquoted <c>schema.name</c>, for diagnostics only.</summary>
    /// <returns>The schema and name joined by a period.</returns>
    public override string ToString() => $"{Schema}.{Name}";

    private static void Validate(string identifier, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier, paramName);
        if (identifier.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("A table identifier cannot contain NUL.", paramName);
    }
}
