using System.Text.RegularExpressions;

namespace Gloaming.StorageVerification.SqlServer;

// Finds the names in the text of a check or an index filter.
internal static partial class StoredNames
{
    // Gives none when the text is not in the stored form.
    internal static IReadOnlyList<StoredName> Read(string text) =>
        [
            .. StoredForm()
                .Match(text)
                .Groups["name"]
                .Captures.Select(name => new StoredName(
                    name.Value[1..^1].Replace("]]", "]", StringComparison.Ordinal),
                    name.Index,
                    name.Length
                )),
        ];

    // The form in which SQL Server stores such a text, measured on 2022 and 2025, and not the T-SQL
    // language:
    //   text    = { other | literal | name }
    //   literal = ' { any character but ' } '       a doubled quote reads as two literals side by side
    //   name    = [ { any character but ] , or ]] } ]
    //   other   = any character but ' " [ ]
    // The atomic groups keep the time linear in the text, also for one that doesn't match.
    [GeneratedRegex(
        """\A(?>[^\[\]'"]+|'[^']*'|(?<name>\[(?>[^\]]+|\]\])*\]))*\z""",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex StoredForm();
}
