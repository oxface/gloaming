namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

// Structural comparison of a deployed policy clause (pg_get_expr) with the expected predicate.
// Deparse output differs from the migration text and across PostgreSQL versions in grouping
// parentheses, implicit ::text casts, identifier quoting and keyword case. Those differences are
// dropped; the column, operator, collation, setting literal and uuid cast must match token by token.
internal static class PolicyExpression
{
    internal static bool Matches(string? deployed, string expected) =>
        deployed is not null
        && Tokens(deployed) is { } actual
        && Tokens(expected) is { } wanted
        && actual.SequenceEqual(wanted, StringComparer.Ordinal);

    private static List<string>? Tokens(string sql)
    {
        var tokens = new List<string>();
        int index = 0;
        while (index < sql.Length)
        {
            char current = sql[index];
            int start = index;
            if (char.IsWhiteSpace(current) || current is '(' or ')')
                index++;
            else if (current is '\'' or '"')
            {
                index = Quoted(sql, index);
                if (index < 0)
                    return null;

                string token = sql[start..index];
                // A quoted identifier needing no quotes equals its bare, case-folded spelling.
                tokens.Add(current == '"' && IsBareIdentifier(token[1..^1]) ? token[1..^1] : token);
            }
            else if (char.IsAsciiLetter(current) || current == '_')
            {
                while (
                    index < sql.Length
                    && (char.IsAsciiLetterOrDigit(sql[index]) || sql[index] is '_' or '$')
                )
                    index++;

                tokens.Add(sql[start..index].ToLowerInvariant());
            }
            else if (current == ':' && index + 1 < sql.Length && sql[index + 1] == ':')
            {
                index += 2;
                tokens.Add("::");
            }
            else
            {
                index++;
                tokens.Add(current.ToString());
            }
        }

        // Implicit casts to text, such as 'setting'::text or a varchar column's ::text.
        for (int position = tokens.Count - 2; position >= 0; position--)
            if (tokens[position] == "::" && tokens[position + 1] == "text")
                tokens.RemoveRange(position, 2);

        return tokens;
    }

    private static int Quoted(string sql, int index)
    {
        char quote = sql[index++];
        while (index < sql.Length)
        {
            if (sql[index++] != quote)
                continue;

            if (index < sql.Length && sql[index] == quote)
                index++;
            else
                return index;
        }

        return -1;
    }

    private static bool IsBareIdentifier(string name) =>
        name.Length > 0
        && (char.IsAsciiLetterLower(name[0]) || name[0] == '_')
        && name.All(character =>
            char.IsAsciiLetterLower(character)
            || char.IsAsciiDigit(character)
            || character is '_' or '$'
        );
}
