using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gloaming.StorageVerification.Sqlite;

// What only the stored CREATE statements of one table and its indexes say, in one spelling: lower
// case, unquoted names and single spaces. SQLite keeps a statement as it was written, and quotes a
// renamed column in it.
internal sealed partial class SqliteDefinitions
{
    private readonly List<string> _checks = [];
    private readonly Dictionary<string, string> _collations = [];
    private readonly Dictionary<string, string> _conflicts = [];
    private readonly Dictionary<string, string> _defaults = [];

    // One for each foreign key, in the order of the statement; null for one that is not deferred.
    private readonly List<string?> _deferrals = [];
    private readonly Dictionary<string, string> _predicates = [];

    // The kind is "table", "index" or "default", and the text a statement or, for a default, its
    // expression.
    internal void Add(string kind, string name, string sql)
    {
        string[] tokens =
        [
            .. Token()
                .Matches(sql)
                .Select(match => match.Value)
                .Where(token =>
                    !IsSpace(token[0])
                    && !token.StartsWith("--", StringComparison.Ordinal)
                    && !token.StartsWith("/*", StringComparison.Ordinal)
                ),
        ];
        switch (kind)
        {
            case "table":
                ReadTable(tokens);
                break;
            case "index":
                int where = Array.FindIndex(tokens, token => Is(token, "WHERE"));
                if (where >= 0)
                    _predicates[name] = Text(tokens[(where + 1)..]);
                break;
            // DEFAULT NULL is no default: a NOT NULL column still refuses an insert without it.
            case "default" when !(tokens is [var only] && Is(only, "NULL")):
                _defaults[Lower(name)] = Text(tokens);
                break;
        }
    }

    internal string ToJson() =>
        JsonSerializer.Serialize(
            new
            {
                checks = _checks,
                collations = _collations,
                conflicts = _conflicts,
                defaults = _defaults,
                deferrals = _deferrals.AsEnumerable().Reverse(),
                predicates = _predicates,
            }
        );

    // A column or constraint starts after the table's opening parenthesis and after each comma at
    // that depth. A CHECK belongs to the table wherever it is written. A key's conflict clause follows
    // the key, whose columns are the column it is written on or the list after it. A defer clause belongs
    // to the last foreign key before it, and the last clause counts.
    private void ReadTable(string[] tokens)
    {
        int depth = 0;
        string item = "";
        string? key = null;
        for (int index = 0; index < tokens.Length; index++)
        {
            string token = tokens[index];
            if (depth == 1 && Is(token, "CHECK"))
            {
                int end = Closing(tokens, index + 1);
                _checks.Add(Text(tokens[(index + 1)..(end + 1)]));
                index = end;
                continue;
            }

            if (depth == 1 && Is(token, "COLLATE"))
                _collations[item] = Name(tokens[index + 1]).ToUpperInvariant();

            if (depth == 1 && Is(token, "REFERENCES"))
                _deferrals.Add(null);

            if (depth == 1 && Is(token, "DEFERRABLE") && _deferrals.Count > 0)
                _deferrals[^1] = IsDeferred(tokens, index)
                    ? "declared DEFERRABLE INITIALLY DEFERRED, and the stores need a violation to fail its own statement and not the commit; SQLite can't alter a key, so create a new table from the DDL text and copy the rows into it"
                    : null;

            if (depth == 1 && (Is(token, "PRIMARY") || Is(token, "UNIQUE")))
                key = item;
            else if (depth == 1 && Is(token, "NOT"))
                key = null;
            else if (depth == 1 && key is not null && token == "(")
                key = KeyColumns(tokens[(index + 1)..Closing(tokens, index)]);
            // ABORT is the default.
            else if (
                depth == 1
                && key is not null
                && Is(token, "CONFLICT")
                && !Is(tokens[index + 1], "ABORT")
            )
                _conflicts[key] =
                    $"declared ON CONFLICT {tokens[index + 1].ToUpperInvariant()}, and the stores need a duplicate to fail only its own statement; SQLite can't alter a key, so create a new table from the DDL text and copy the rows into it";

            depth += token switch
            {
                "(" => 1,
                ")" => -1,
                _ => 0,
            };
            if (depth == 1 && token is "(" or ",")
            {
                item = Name(tokens[index + 1]);
                key = null;
            }
        }
    }

    // SQLite checks a key at once under every other spelling of the clause, also under NOT DEFERRABLE
    // INITIALLY DEFERRED.
    private static bool IsDeferred(string[] tokens, int index) =>
        !Is(tokens[index - 1], "NOT")
        && Is(tokens[index + 1], "INITIALLY")
        && Is(tokens[index + 2], "DEFERRED");

    // The first token after the start and after each comma; a collation or an order can follow it.
    private static string KeyColumns(string[] tokens) =>
        string.Join(
            ", ",
            tokens.Where((_, index) => index == 0 || tokens[index - 1] == ",").Select(Name)
        );

    private static int Closing(string[] tokens, int opening)
    {
        int depth = 0;
        for (int index = opening; index < tokens.Length; index++)
        {
            if (tokens[index] == "(")
                depth++;
            else if (tokens[index] == ")" && --depth == 0)
                return index;
        }

        return tokens.Length - 1;
    }

    private static bool IsSpace(char character) =>
        character is ' ' or (>= '\t' and <= '\r') or '\uFEFF';

    private static bool Is(string token, string keyword) =>
        token.Equals(keyword, StringComparison.OrdinalIgnoreCase);

    private static string Text(string[] tokens) =>
        string.Join(' ', tokens.Select(token => token[0] == '\'' ? token : Name(token)))
            .Replace("( ", "(", StringComparison.Ordinal)
            .Replace(" )", ")", StringComparison.Ordinal)
            .Replace(" ,", ",", StringComparison.Ordinal);

    // Where only a name can stand, SQLite takes a string as the name too.
    private static string Name(string token) =>
        Lower(token[0] is '"' or '\'' or '`' or '[' ? token[1..^1] : token);

    // SQLite folds only ASCII letters in a name.
    private static string Lower(string name) =>
        string.Concat(
            name.Select(letter =>
                char.IsAsciiLetterUpper(letter) ? char.ToLowerInvariant(letter) : letter
            )
        );

    // A string, a quoted name, a comment, white space, a word or number, an operator or one other
    // character. SQLite takes a dollar sign and every character outside ASCII as part of a word; only a
    // byte order mark that is not inside a word is white space. An open comment ends with the text.
    [GeneratedRegex(
        """
        '(?:[^']|'')*'|"(?:[^"]|"")*"|`(?:[^`]|``)*`|\[[^\]]*\]|--[^\n]*|/\*.*?(?:\*/|\z)|[ \t-\r\uFEFF]+|[\w.$\u0080-\uFFFF]+|[<>=!|]+|.
        """,
        RegexOptions.CultureInvariant | RegexOptions.Singleline
    )]
    private static partial Regex Token();
}
