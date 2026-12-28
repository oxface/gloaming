using System.Text.RegularExpressions;

namespace Gloaming.Messaging.StorageBehaviour;

// A DDL text taken apart by its lines, so that a scenario can break every column, key, check and
// index of it in turn. The packages write one of them per line.
public sealed partial class DdlText
{
    private const string AlwaysTrue = "CHECK (1 = 1)";

    private readonly string[] _lines;

    public DdlText(string sql)
    {
        _lines = sql.Split('\n');
        Columns =
        [
            .. _lines
                .Select((line, index) => (Match: ColumnLine().Match(line), index))
                .Where(line => line.Match.Success)
                .Select(line => new Column(
                    line.index,
                    line.Match.Groups["name"].Value,
                    line.Match.Groups["definition"].Value
                )),
        ];
    }

    public IReadOnlyList<Column> Columns { get; }

    private bool HasForeignKey => _lines.Any(line => IsConstraint(line, "FOREIGN KEY"));

    // The columns of a primary key can't be made nullable.
    public bool IsInPrimaryKey(Column column) =>
        column.Definition.Contains("PRIMARY KEY", StringComparison.Ordinal)
        || _lines.Any(line => IsConstraint(line, "PRIMARY KEY") && Names(line, column.Name));

    public string Without(Column column) => Rename(column.Name, column.Name + "_old");

    public string Rename(string column, string name) =>
        Regex.Replace(string.Join('\n', _lines), $@"\b{column}\b", name);

    // Every name of a column in another spelling, wherever the text writes one.
    public string Respelled(Func<string, string> spell) =>
        Columns
            .Select(column => column.Name)
            .Distinct()
            .Aggregate(this, (text, name) => new(text.Rename(name, spell(name))))
            .ToString();

    // Such as Causation_Id for causation_id.
    public static string InTitleCase(string name) =>
        string.Join(
            '_',
            name.Split('_').Select(word => char.ToUpperInvariant(word[0]) + word[1..])
        );

    // Every column of that name, because both columns of a foreign key have one type.
    public string With(Column column, string definition) =>
        Columns
            .Where(other => other.Name == column.Name)
            .Aggregate(this, (text, other) =>
                new(
                    text.WithLine(other.Line, Line(other.Name, definition, text._lines[other.Line]))
                )
            )
            .ToString();

    public string WithOnly(Column column, string definition) =>
        WithLine(column.Line, Line(column.Name, definition, _lines[column.Line]));

    public string WithColumns(IEnumerable<string> definitions) =>
        WithLine(
            Columns[0].Line,
            string.Concat(definitions.Select(definition => $"    {definition},\n"))
                + _lines[Columns[0].Line]
        );

    // Every key and check, missing and changed.
    public IEnumerable<Broken> BrokenConstraints()
    {
        for (int index = 0; index < _lines.Length; index++)
        {
            string line = _lines[index].TrimEnd(',');
            string comma = _lines[index][line.Length..];
            var column = Columns.FirstOrDefault(column => column.Line == index);
            if (column is null && !IsConstraint(line, ""))
                continue;

            string[] names = [.. NamesIn(line)];
            bool primary = line.Contains("PRIMARY KEY", StringComparison.Ordinal);
            if (column is not null)
            {
                foreach (string part in new[] { " PRIMARY KEY", " UNIQUE" })
                {
                    if (line.Contains(part, StringComparison.Ordinal))
                        yield return new(
                            WithLine(
                                index,
                                line.Replace(part, "", StringComparison.Ordinal) + comma
                            ),
                            names
                        );
                }
            }
            // A foreign key needs the primary key it references.
            else if (primary && HasForeignKey && !IsAfterForeignTable(index))
                yield return new(
                    string.Join(
                        '\n',
                        _lines.Select(
                            (other, at) =>
                                at == index || IsConstraint(other, "FOREIGN KEY")
                                    ? "    " + AlwaysTrue + other[other.TrimEnd(',').Length..]
                                    : other
                        )
                    ),
                    names
                )
                {
                    Count = 2,
                };
            else
                yield return new(WithLine(index, "    " + AlwaysTrue + comma), names);

            int check = line.IndexOf("CHECK (", StringComparison.Ordinal);
            if (check >= 0)
            {
                string expression = line[(check + "CHECK ".Length)..];
                if (column is not null)
                    yield return new(WithLine(index, line[..check].TrimEnd() + comma), names);

                yield return new(
                    WithLine(index, $"{line[..check]}CHECK ({expression} OR 1 = 1){comma}"),
                    names
                );
            }

            if (
                primary
                && column is null
                && SwapKeys(line) != line
                && (!HasForeignKey || IsAfterForeignTable(index))
            )
                yield return new(WithLine(index, SwapKeys(line) + comma), names);
        }
    }

    // Every index: missing, with its keys in another order, and without each of its clauses.
    public IEnumerable<Broken> BrokenIndexes()
    {
        for (int index = 0; index < _lines.Length; index++)
        {
            string line = _lines[index];
            if (!IndexLine().IsMatch(line))
                continue;

            string[] names = [.. NamesIn(line)];
            yield return new(WithLine(index, ""), names);
            foreach (
                string other in new[]
                {
                    SwapKeys(line),
                    line.Replace("CREATE UNIQUE ", "CREATE ", StringComparison.Ordinal),
                    IncludeClause().Replace(line, ""),
                    WhereClause().Replace(line, ";"),
                }.Where(other => other != line)
            )
                yield return new(WithLine(index, other), names);
        }
    }

    // The key columns of each index, as the text lists them.
    public IEnumerable<string> IndexKeys =>
        _lines
            .Where(line => IndexLine().IsMatch(line))
            .Select(line => KeyList().Match(line).Groups["keys"].Value);

    public string WithoutIndex(string firstKeys) =>
        WithLine(
            Array.FindIndex(_lines, line =>
                IndexLine().IsMatch(line)
                && line.Contains($"({firstKeys}", StringComparison.Ordinal)
            ),
            ""
        );

    public string WithoutCheck(string expression) =>
        WithLine(
            Array.FindIndex(_lines, line =>
                IsConstraint(line, "") && line.Contains(expression, StringComparison.Ordinal)
            ),
            "    " + AlwaysTrue + ","
        );

    public override string ToString() => string.Join('\n', _lines);

    // The quoted name of each table that the text creates.
    public IEnumerable<string> QuotedTables() =>
        _lines
            .Select(line => CreateLine().Match(line))
            .Where(match => match.Success)
            .Select(match => match.Groups["table"].Value);

    private string WithLine(int index, string line) =>
        string.Join('\n', _lines.Select((other, at) => at == index ? line : other));

    private bool IsAfterForeignTable(int index) =>
        _lines[..index].Count(line => CreateLine().IsMatch(line)) == 2;

    private IEnumerable<string> NamesIn(string line) =>
        Columns.Select(column => column.Name).Distinct().Where(name => Names(line, name));

    private static bool Names(string line, string column) => Regex.IsMatch(line, $@"\b{column}\b");

    private static string Line(string name, string definition, string old) =>
        $"    {name} {definition}{(old.EndsWith(',') ? "," : "")}";

    private static bool IsConstraint(string line, string keyword) =>
        ConstraintLine().IsMatch(line) && line.Contains(keyword, StringComparison.Ordinal);

    private static string SwapKeys(string line) =>
        FirstKeys().Replace(line, "(${second}, ${first}", 1);

    [GeneratedRegex(@"^    (?<name>[a-z_]+) (?<definition>.+?),?$")]
    private static partial Regex ColumnLine();

    [GeneratedRegex("^    (CONSTRAINT|PRIMARY KEY|FOREIGN KEY|CHECK)")]
    private static partial Regex ConstraintLine();

    [GeneratedRegex(@"^CREATE TABLE (?<table>.+) \($")]
    private static partial Regex CreateLine();

    [GeneratedRegex("^CREATE (UNIQUE )?(CLUSTERED )?INDEX ")]
    private static partial Regex IndexLine();

    [GeneratedRegex(@"\((?<first>[a-z_]+), (?<second>[a-z_]+)")]
    private static partial Regex FirstKeys();

    [GeneratedRegex(@"\((?<keys>[a-z_]+(, [a-z_]+)*)\)")]
    private static partial Regex KeyList();

    [GeneratedRegex(@" INCLUDE \([^)]*\)")]
    private static partial Regex IncludeClause();

    [GeneratedRegex(" WHERE .*;$")]
    private static partial Regex WhereClause();

    public sealed record Column(int Line, string Name, string Definition)
    {
        public bool IsRequired =>
            Definition.Contains("NOT NULL", StringComparison.Ordinal)
            && !Definition.Contains("DEFAULT", StringComparison.Ordinal);

        public string OtherNullability =>
            Definition.Contains(" NOT NULL", StringComparison.Ordinal)
                ? Definition.Replace(" NOT NULL", "", StringComparison.Ordinal)
                : Regex.Replace(Definition, " NULL$", "") + " NOT NULL";

        // A default, with its name if it has one, comes after the type and nullability, and before
        // a check.
        public string WithoutDefault =>
            Regex.Replace(Definition, @"( CONSTRAINT \S+)? DEFAULT .+?(?= CHECK |$)", "");
    }

    // A text that lacks one thing, the columns that thing names, and how many differences it makes.
    public sealed record Broken(string Sql, IReadOnlyList<string> Names)
    {
        public int Count { get; init; } = 1;
    }
}
