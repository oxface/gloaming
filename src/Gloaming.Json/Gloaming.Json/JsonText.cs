using System.Text;

namespace Gloaming.Json;

/// <summary>Rewrites JSON text without changing the value it holds.</summary>
public static class JsonText
{
    /// <summary>Returns JSON text without the whitespace outside its strings.</summary>
    /// <param name="json">JSON text, such as a JSON column read as text.</param>
    /// <returns>The same JSON value with no whitespace between its tokens.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="json"/> is <see langword="null"/>.
    /// </exception>
    /// <remarks>
    /// Some databases render a stored value with a space after every <c>,</c> and <c>:</c>, so a
    /// value that one store accepted can read back longer than the next store's budget. Strings,
    /// escapes included, and numbers are copied unchanged. The text is not validated: the caller
    /// parses the result. Whitespace is the four JSON whitespace characters: space, tab, line feed
    /// and carriage return.
    /// </remarks>
    public static string Compact(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        var compact = new StringBuilder(json.Length);
        bool inString = false;
        for (int index = 0; index < json.Length; index++)
        {
            char current = json[index];
            if (inString)
            {
                compact.Append(current);
                if (current == '\\' && index + 1 < json.Length)
                    compact.Append(json[++index]);
                else if (current == '"')
                    inString = false;
            }
            else if (current == '"')
            {
                inString = true;
                compact.Append(current);
            }
            else if (current is not (' ' or '\t' or '\n' or '\r'))
                compact.Append(current);
        }

        return compact.ToString();
    }
}
