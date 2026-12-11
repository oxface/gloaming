using System.Text;
using System.Text.Json;

namespace Gloaming.Json;

/// <summary>
/// Admits a JSON value for durable storage as PostgreSQL JSONB, within the depth that retained
/// readers parse and a fixed budget on the text PostgreSQL renders from the stored value.
/// </summary>
public static class JsonAdmission
{
    private const int Depth = 64;

    // Canonical size: the UTF-8 length of PostgreSQL's jsonb text rendering, not the raw input.
    private const int MaximumBytes = 1024 * 1024;

    // Any larger exponent is outside the numeric range; clamping keeps the arithmetic finite.
    private const long ExponentClamp = 1_000_000_000_000;

    // PostgreSQL numeric limits, which jsonb applies to every JSON number it stores. Numeric
    // input also refuses an exponent beyond PG_INT32_MAX / 2 (PostgreSQL 16 and later) or of at
    // least that magnitude (earlier versions), whatever its digits; this bound holds for both.
    private const long MaximumIntegerDigits = 131_072;
    private const long MaximumFractionDigits = 16_383;
    private const long MaximumExponent = 1_073_741_822;

    /// <summary>
    /// The most nested JSON containers an admitted value can have: 64. A reader of a stored
    /// wrapper around an admitted value allows this depth plus the wrapper's own containers.
    /// </summary>
    public static int MaximumDepth => Depth;

    /// <summary>
    /// Admits a value of at most 64 nested JSON containers and at most 1 MiB (1,048,576 bytes)
    /// of canonical JSON: the UTF-8 length of the text PostgreSQL renders from the stored JSONB
    /// value. Numbers and strings must also be values PostgreSQL JSONB can store. The limits are
    /// fixed. Objects may repeat a property name.
    /// </summary>
    /// <param name="value">
    /// A defined JSON value, possibly from a parser or serializer that allowed more depth. JSON
    /// <c>null</c> is admitted; reject it in the caller when the value is required.
    /// </param>
    /// <param name="subject">
    /// The caller-supplied label for a rejected value, such as "message payload". Do not
    /// include the payload or other sensitive data in this label.
    /// </param>
    /// <returns>
    /// An independently owned copy with the original JSON text. The source document may be
    /// disposed after this call.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="value"/> is undefined, or <paramref name="subject"/> is blank.
    /// </exception>
    /// <exception cref="JsonException">
    /// <paramref name="value"/> nests more than 64 containers, exceeds the canonical size budget,
    /// contains a number with more than 131,072 integer digits or 16,383 fraction digits in
    /// positional notation or with an exponent beyond ±1,073,741,822, contains an escaped NUL
    /// (<c>\u0000</c>) or unpaired surrogate in a string or property name, or cannot be parsed
    /// as standard JSON.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The source document was disposed before admission.</exception>
    /// <remarks>
    /// Counts duplicate object members conservatively. This is not a limit on the length of raw
    /// input. Admission assumes a UTF-8 database encoding.
    /// </remarks>
    public static JsonElement Admit(JsonElement value, string subject) =>
        Admit(value, subject, allowDuplicateProperties: true);

    /// <summary>
    /// Admits a value within the same limits as <see cref="Admit(JsonElement, string)"/> and,
    /// when <paramref name="allowDuplicateProperties"/> is <see langword="false"/>, only if no
    /// object repeats a property name. PostgreSQL JSONB keeps only the last of repeated names, so
    /// a value with them is not stored as admitted.
    /// </summary>
    /// <param name="value">
    /// A defined JSON value, possibly from a parser or serializer that allowed more depth or
    /// repeated property names. JSON <c>null</c> is admitted; reject it in the caller when the
    /// value is required.
    /// </param>
    /// <param name="subject">
    /// The caller-supplied label for a rejected value, such as "message payload". Do not
    /// include the payload or other sensitive data in this label.
    /// </param>
    /// <param name="allowDuplicateProperties">
    /// Whether an object at any nesting level may repeat a property name. Names are compared
    /// ordinally after decoding escapes, as JSONB compares keys.
    /// </param>
    /// <returns>
    /// An independently owned copy with the original JSON text. The source document may be
    /// disposed after this call.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="value"/> is undefined, or <paramref name="subject"/> is blank.
    /// </exception>
    /// <exception cref="JsonException">
    /// <paramref name="value"/> violates a limit of <see cref="Admit(JsonElement, string)"/>,
    /// or repeats a property name in one object when <paramref name="allowDuplicateProperties"/>
    /// is <see langword="false"/>. The message does not include the name.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The source document was disposed before admission.</exception>
    /// <remarks>
    /// This is not a limit on the length of raw input. Admission assumes a UTF-8 database
    /// encoding.
    /// </remarks>
    public static JsonElement Admit(
        JsonElement value,
        string subject,
        bool allowDuplicateProperties
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        if (value.ValueKind == JsonValueKind.Undefined)
            throw new ArgumentException("Supply a defined JSON value.", nameof(value));

        byte[] utf8 = Encoding.UTF8.GetBytes(value.GetRawText());
        // Match the retained readers' default 64-container depth even when the producer
        // parsed or serialized its document with a larger limit.
        using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = Depth });
        if (CanonicalLength(utf8, subject) > MaximumBytes)
            throw new JsonException(
                $"The {subject} exceeds {MaximumBytes} bytes of canonical JSON."
            );

        if (!allowDuplicateProperties)
            RequireUniqueProperties(document.RootElement, subject);

        return document.RootElement.Clone();
    }

    // The native AllowDuplicateProperties parser option names the repeated property in its
    // message; admission messages never include any part of the value.
    private static void RequireUniqueProperties(JsonElement root, string subject)
    {
        var pending = new Stack<JsonElement>();
        pending.Push(root);
        while (pending.TryPop(out var value))
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                        throw new JsonException(
                            $"The {subject} repeats a property name within one object, and PostgreSQL JSONB keeps only the last one."
                        );

                    if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        pending.Push(property.Value);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                    if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        pending.Push(item);
            }
        }
    }

    // Approximates PostgreSQL's jsonb text output: ", " and ": " separators and no other
    // whitespace, numerics in positional notation and strings re-escaped by jsonb's rules.
    // Duplicate object keys all count, although jsonb keeps only the last one. Counting stops
    // once the budget is exceeded, so huge renderings are never materialized. A number or
    // string that jsonb cannot store throws when the count reaches it.
    private static long CanonicalLength(ReadOnlySpan<byte> utf8, string subject)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = MaximumDepth });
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
                JsonTokenType.PropertyName => StringLength(reader.ValueSpan, subject) + 2,
                JsonTokenType.String => StringLength(reader.ValueSpan, subject),
                JsonTokenType.Number => NumberLength(reader.ValueSpan, subject),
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
    // quote, backslash and control characters (\b \f \n \r \t, otherwise \u00XX). PostgreSQL
    // text cannot hold NUL, and jsonb accepts an escaped surrogate only as a high-low pair.
    private static long StringLength(ReadOnlySpan<byte> escaped, string subject)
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

            if (unit is 0 or (>= 0xD800 and <= 0xDFFF))
                throw new JsonException(
                    $"The {subject} contains an escaped NUL or unpaired surrogate, which PostgreSQL text cannot store."
                );

            length += unit switch
            {
                '\b' or '\f' or '\n' or '\r' or '\t' or '"' or '\\' => 2,
                < 0x20 => 6,
                < 0x80 => 1,
                < 0x800 => 2,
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
    // the mantissa's fraction digit count minus the exponent, and at least zero. numeric stores
    // at most 131,072 integer digits and a scale of at most 16,383, even for zero, and its input
    // bounds the exponent whatever the digits (see MaximumExponent).
    private static long NumberLength(ReadOnlySpan<byte> number, string subject)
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
        long integerPart = firstNonZero < 0 ? 0 : integerDigits + exponent - firstNonZero;
        if (
            integerPart > MaximumIntegerDigits
            || scale > MaximumFractionDigits
            || Math.Abs(exponent) > MaximumExponent
        )
            throw new JsonException(
                $"The {subject} contains a number outside PostgreSQL's numeric range: more than {MaximumIntegerDigits} integer digits or {MaximumFractionDigits} fraction digits, or an exponent beyond {MaximumExponent}."
            );

        long rendered = Math.Max(1, integerPart);
        if (negative && firstNonZero >= 0)
            rendered++;

        return rendered + (scale > 0 ? scale + 1 : 0);
    }
}
