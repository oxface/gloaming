using System.Text;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

// PostgreSQL renders a stored jsonb value with a space after every ',' and ':'. Relays enqueue a
// retained payload without that whitespace, so the outbox measures about what was staged rather
// than the rendering. Strings are copied unchanged, escapes included.
internal static class RenderedJson
{
    internal static string Compact(string rendered)
    {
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
