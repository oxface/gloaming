using System.Text;

namespace Gloaming.StorageVerification.SqlServer;

// Writes the text of a check or an index filter in the spelling of the expected columns.
internal static class StoredText
{
    // The columns are those that the server holds equal to a name. A name with none or several stays
    // as it is, and so does everything that is not a name.
    internal static string Respell(string text, ILookup<string, string> columns)
    {
        var respelled = new StringBuilder();
        int copied = 0;
        foreach (var name in StoredNames.Read(text))
        {
            if (columns[name.Name].ToArray() is not [var column])
                continue;

            respelled.Append(text, copied, name.Index - copied).Append(Quote(column));
            copied = name.Index + name.Length;
        }

        return respelled.Append(text, copied, text.Length - copied).ToString();
    }

    internal static string Quote(string name) =>
        $"[{name.Replace("]", "]]", StringComparison.Ordinal)}]";
}
