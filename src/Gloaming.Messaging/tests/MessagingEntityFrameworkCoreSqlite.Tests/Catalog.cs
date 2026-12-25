using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// Every table, column, key, index, foreign key and check of a database, each on one line. Left out
// are the order of the columns, because EF sorts them by name and Gloaming's SQL names each one,
// and the names of keys, which EF always writes and the DDL text never.
internal static partial class Catalog
{
    // A foreign key without columns references the primary key of its table.
    private const string Entries = """
        WITH tables AS (
            SELECT name, strict, wr FROM pragma_table_list
            WHERE schema = 'main' AND name NOT LIKE 'sqlite\_%' ESCAPE '\'
        )
        SELECT concat_ws(' ', 'object', type, name, tbl_name) FROM sqlite_schema WHERE sql IS NOT NULL
        UNION ALL
        SELECT concat_ws(' ', 'table', name, 'strict', strict, 'without rowid', wr) FROM tables
        UNION ALL
        SELECT concat_ws(' ', 'column', t.name, c.name, c.type, 'not null', c."notnull",
            'default', c.dflt_value, 'key', c.pk, 'hidden', c.hidden)
        FROM tables t, pragma_table_xinfo(t.name) c
        UNION ALL
        SELECT concat_ws(' ', 'index', t.name, iif(i.origin = 'c', i.name, i.origin), 'unique',
            i."unique", 'partial', i.partial, (
                SELECT group_concat(concat_ws(' ', name, coll, "desc"), ', ' ORDER BY seqno)
                FROM pragma_index_xinfo(i.name) WHERE key
            ))
        FROM tables t, pragma_index_list(t.name) i
        UNION ALL
        SELECT concat_ws(' ', 'foreign key', t.name, f.id, f.seq, f."from", f."table",
            coalesce(f."to", (SELECT name FROM pragma_table_info(f."table") WHERE pk = f.seq + 1)),
            f.on_update, f.on_delete, f."match")
        FROM tables t, pragma_foreign_key_list(t.name) f
        """;

    internal static string[] Read(SqliteConnection connection)
    {
        var entries = connection.Read(Entries).ToList();
        Assert.NotEmpty(entries);

        // SQLite keeps the rest only as the text of the statement.
        foreach (
            string statement in connection.Read(
                "SELECT type || ' ' || tbl_name || ' ' || sql FROM sqlite_schema WHERE sql IS NOT NULL"
            )
        )
        {
            string sql = Space()
                .Replace(statement.Replace("\"", "", StringComparison.Ordinal), " ");
            entries.AddRange(
                sql.StartsWith("index", StringComparison.Ordinal) ? [sql] : InText(sql)
            );
        }

        return [.. entries.Order(StringComparer.Ordinal)];
    }

    // The named checks, and what a column or a key can have that no pragma shows.
    private static IEnumerable<string> InText(string sql)
    {
        int opening = sql.IndexOf('(', StringComparison.Ordinal);
        string table = sql[..opening];
        int depth = 0;
        int start = opening + 1;
        for (int index = opening; index < sql.Length; index++)
        {
            depth += sql[index] switch
            {
                '(' => 1,
                ')' => -1,
                _ => 0,
            };
            if (!(sql[index] == ',' && depth == 1) && !(sql[index] == ')' && depth == 0))
                continue;

            string item = sql[start..index].Trim();
            start = index + 1;
            if (item.Contains("CHECK (", StringComparison.Ordinal))
                yield return table + item;

            foreach (Match clause in Clause().Matches(item))
                yield return $"{table}{item.Split(' ')[0]} {clause.Value}";
        }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    [GeneratedRegex(@"COLLATE \w+|ON CONFLICT \w+|AUTOINCREMENT|(NOT )?DEFERRABLE.*")]
    private static partial Regex Clause();
}
