namespace Gloaming.StorageVerification.StorageAuthoring;

// One table as its database describes it, and what a live one lacks. Nothing here depends on the
// database: each side's definitions are text that the same server rendered, and a live name that
// the database holds equal to an expected one arrives in the expected spelling.
internal sealed class TableShape(
    IReadOnlyList<TableShape.Column> columns,
    IReadOnlyList<TableShape.Part> parts
)
{
    internal IReadOnlyList<Column> Columns { get; } = columns;

    internal IReadOnlyList<Part> Parts { get; } = parts;

    // Looks from this shape, the expected one, to the live one. The consumer's additions are
    // accepted, except a column that is NOT NULL, has no default and is not filled by the database.
    internal IEnumerable<string> Differences(
        TableShape live,
        IReadOnlyList<string> tightenableColumns
    ) =>
        live.Columns.Count == 0
            ? ["the table is missing, or this connection cannot see it."]
            : ColumnDifferences(live, tightenableColumns).Concat(PartDifferences(live));

    private IEnumerable<string> ColumnDifferences(
        TableShape live,
        IReadOnlyList<string> tightenableColumns
    )
    {
        var added = live.Columns.ToDictionary(column => column.Name, StringComparer.Ordinal);
        foreach (var column in Columns)
        {
            if (!added.Remove(column.Name, out var found))
            {
                yield return $"column {column.Name} is missing; expected {column}.";
                continue;
            }

            var definition = found with { Defect = null };
            if (
                definition != column
                && !(
                    tightenableColumns.Contains(column.Name)
                    && definition with { AllowsNull = true } == column
                )
            )
                yield return $"column {column.Name} is {found}; expected {column}.";

            // Where the text allows null, the stores don't count on the constraint.
            if (found.Defect is not null && !column.AllowsNull)
                yield return $"column {column.Name} is {found.Defect}.";
        }

        foreach (var column in added.Values)
        {
            if (column is { AllowsNull: false, Default: null, IsFilled: false })
                yield return $"column {column.Name} is not in this version's DDL text, and as NOT NULL without a default it refuses an insert that leaves it out, unless a trigger fills it. "
                    + "If it is a missing column under its old name, rename it. Otherwise allow null or give it a default; drop it only if nothing needs its data.";
        }
    }

    private IEnumerable<string> PartDifferences(TableShape live)
    {
        foreach (var part in Parts)
        {
            Part[] found =
            [
                .. live.Parts.Where(other =>
                    other.Kind == part.Kind && other.Definition == part.Definition
                ),
            ];
            if (found.Length == 0 && OtherPrimaryKey(live, part) is { } other)
                yield return $"{part.Kind} is {other.Definition}; expected {part.Definition}.";
            else if (found.Length == 0)
                yield return $"{part.Kind} is missing: {part.Definition}.";
            else if (found.All(other => other.Defect is not null))
                yield return $"{part.Kind} {part.Definition} is {found[0].Defect}.";
        }
    }

    // A table has at most one, so it is another one and not missing.
    private static Part? OtherPrimaryKey(TableShape live, Part part) =>
        part.Kind == "primary key"
            ? live.Parts.FirstOrDefault(other => other.Kind == part.Kind)
            : null;

    internal sealed record Column(
        string Name,
        string Type,
        bool AllowsNull,
        string? Default,
        bool IsFilled,
        string? Defect
    )
    {
        public override string ToString() =>
            Type + (AllowsNull ? "" : " NOT NULL") + (Default is null ? "" : " DEFAULT " + Default);
    }

    internal sealed record Part(string Kind, string Definition, string? Defect);
}
