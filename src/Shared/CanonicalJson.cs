using System.Text;
using System.Text.Json;

namespace Gloaming;

// Shared by source link into each assembly that admits durable JSON payloads; not public API.
internal static class CanonicalJson
{
    // Canonical size: the UTF-8 length of PostgreSQL's jsonb text rendering, not the raw input.
    internal const int MaximumBytes = 1024 * 1024;

    // Any larger exponent renders far beyond the budget; clamping keeps the arithmetic finite.
    private const long ExponentClamp = 1_000_000_000_000;

    /// <summary>Admits a new durable payload within reader depth and the canonical size budget.</summary>
    /// <param name="payload">The caller's JSON value, possibly from a deeper parser or serializer.</param>
    /// <param name="subject">The payload kind named in the rejection, such as "message payload".</param>
    /// <returns>An independently owned copy of the payload.</returns>
    internal static JsonElement Admit(JsonElement payload, string subject)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(payload.GetRawText());
        // Match the retained readers' default 64-container depth even when the producer
        // parsed or serialized its document with a larger limit. Reject before staging.
        using var document = JsonDocument.Parse(utf8);
        if (CanonicalLength(utf8) > MaximumBytes)
            throw new JsonException(
                $"The {subject} exceeds {MaximumBytes} bytes of canonical JSON."
            );

        return document.RootElement.Clone();
    }

    // Approximates PostgreSQL's jsonb text output: ", " and ": " separators and no other
    // whitespace, numerics in positional notation and strings re-escaped by jsonb's rules.
    // Duplicate object keys all count, although jsonb keeps only the last one. Counting stops
    // once the budget is exceeded, so huge renderings are never materialized.
    private static long CanonicalLength(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        // One entry per open container: whether a later item needs a ", " separator.
        var hasItems = new Stack<bool>();
        bool afterPropertyName = false;
        long length = 0;
        while (length <= MaximumBytes && reader.Read())
        {
            var token = reader.TokenType;
            if (token is JsonTokenType.EndObject or JsonTokenType.EndArray)
            {
                hasItems.Pop();
                continue;
            }

            // A value after its property name completes that member rather than starting one.
            if (!afterPropertyName && hasItems.Count > 0)
            {
                if (hasItems.Pop())
                    length += 2;
                hasItems.Push(true);
            }

            afterPropertyName = token == JsonTokenType.PropertyName;
            length += token switch
            {
                JsonTokenType.StartObject or JsonTokenType.StartArray => 2,
                JsonTokenType.PropertyName => StringLength(reader.ValueSpan) + 2,
                JsonTokenType.String => StringLength(reader.ValueSpan),
                JsonTokenType.Number => NumberLength(reader.ValueSpan),
                JsonTokenType.True or JsonTokenType.Null => 4,
                JsonTokenType.False => 5,
                _ => 0,
            };
            if (token is JsonTokenType.StartObject or JsonTokenType.StartArray)
                hasItems.Push(false);
        }

        return length;
    }

    // Unescaped UTF-8 is emitted unchanged. Escapes are decoded; jsonb output then escapes
    // quote, backslash and control characters (\b \f \n \r \t, otherwise \u00XX).
    private static long StringLength(ReadOnlySpan<byte> escaped)
    {
        long length = 2;
        for (int index = 0; index < escaped.Length; index++)
        {
            if (escaped[index] != (byte)'\\')
            {
                length++;
                continue;
            }

            byte escape = escaped[++index];
            if (escape != (byte)'u')
            {
                length += escape == (byte)'/' ? 1 : 2;
                continue;
            }

            int unit = Hex(escaped.Slice(index + 1, 4));
            index += 4;
            if (
                unit is >= 0xD800 and <= 0xDBFF
                && index + 6 < escaped.Length
                && escaped[index + 1] == (byte)'\\'
                && escaped[index + 2] == (byte)'u'
                && Hex(escaped.Slice(index + 3, 4)) is >= 0xDC00 and <= 0xDFFF
            )
            {
                length += 4;
                index += 6;
                continue;
            }

            length += unit switch
            {
                '\b' or '\f' or '\n' or '\r' or '\t' or '"' or '\\' => 2,
                < 0x20 => 6,
                < 0x80 => 1,
                < 0x800 => 2,
                // Includes unpaired surrogates, which PostgreSQL rejects at intake.
                _ => 3,
            };
        }

        return length;
    }

    private static int Hex(ReadOnlySpan<byte> digits)
    {
        int value = 0;
        foreach (byte digit in digits)
            value = (value << 4) | HexDigit(digit);

        return value;
    }

    private static int HexDigit(byte digit) =>
        digit switch
        {
            >= (byte)'0' and <= (byte)'9' => digit - '0',
            >= (byte)'a' and <= (byte)'f' => digit - 'a' + 10,
            _ => digit - 'A' + 10,
        };

    // PostgreSQL numeric output is positional: '-' for nonzero negative values, integer digits
    // without leading zeros (at least "0"), then the input scale after a point. That scale is
    // the mantissa's fraction digit count minus the exponent, and at least zero.
    private static long NumberLength(ReadOnlySpan<byte> number)
    {
        bool negative = number[0] == (byte)'-';
        int index = negative ? 1 : 0;
        int integerDigits = 0;
        int fractionDigits = 0;
        int firstNonZero = -1;
        bool fraction = false;
        for (; index < number.Length && number[index] is not ((byte)'e' or (byte)'E'); index++)
        {
            byte current = number[index];
            if (current == (byte)'.')
            {
                fraction = true;
                continue;
            }

            if (current != (byte)'0' && firstNonZero < 0)
                firstNonZero = integerDigits + fractionDigits;
            if (fraction)
                fractionDigits++;
            else
                integerDigits++;
        }

        long exponent = 0;
        if (index < number.Length)
        {
            bool negativeExponent = number[++index] == (byte)'-';
            if (number[index] is (byte)'-' or (byte)'+')
                index++;
            for (; index < number.Length; index++)
                exponent = Math.Min(ExponentClamp, exponent * 10 + (number[index] - '0'));

            if (negativeExponent)
                exponent = -exponent;
        }

        long scale = Math.Max(0, fractionDigits - exponent);
        long rendered = firstNonZero < 0 ? 1 : Math.Max(1, integerDigits + exponent - firstNonZero);
        if (negative && firstNonZero >= 0)
            rendered++;

        return rendered + (scale > 0 ? scale + 1 : 0);
    }
}
