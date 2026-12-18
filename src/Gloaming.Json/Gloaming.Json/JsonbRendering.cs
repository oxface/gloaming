using System.Text;

namespace Gloaming.Json;

/// <summary>
/// Removes the whitespace PostgreSQL adds when it renders a stored JSONB value, so that a store
/// handing a retained value on passes about what was measured when it was written.
/// </summary>
public static class JsonbRendering
{
    /// <summary>
    /// Returns JSON text without the whitespace outside its strings. PostgreSQL renders a JSONB
    /// value with a space after every <c>,</c> and <c>:</c>, so a value one store accepted can
    /// read back longer than the next store's budget. Strings, escapes included, are copied
    /// unchanged; numbers keep the positional form PostgreSQL renders them in.
    /// </summary>
    /// <param name="rendered">JSON text, such as a JSONB column read as text.</param>
    /// <returns>The same JSON value with no whitespace between its tokens.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="rendered"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// The text is not validated: the caller parses the result. Whitespace is the four JSON
    /// whitespace characters: space, tab, line feed and carriage return.
    /// </remarks>
    public static string Compact(string rendered)
    {
        ArgumentNullException.ThrowIfNull(rendered);

        var compact = new StringBuilder(rendered.Length);
        bool inString = false;
        for (int index = 0; index < rendered.Length; index++)
        {
            char current = rendered[index];
            if (inString)
            {
                compact.Append(current);
                if (current == '\\' && index + 1 < rendered.Length)
                    compact.Append(rendered[++index]);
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
