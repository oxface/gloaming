using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Unicode;

namespace Gloaming.Json;

/// <summary>
/// Admits a JSON value for durable storage: within the depth that retained readers parse, and
/// holding only numbers and strings that PostgreSQL JSONB can store. A store bounds the size of
/// what it writes with <see cref="AdmitSize"/>, in UTF-8 bytes of the value's JSON text.
/// </summary>
public static class JsonAdmission
{
    /// <summary>
    /// The size budget a store applies unless it is configured with another: 1 MiB (1,048,576
    /// bytes) of UTF-8 JSON text.
    /// </summary>
    public const int DefaultMaximumBytes = 1024 * 1024;

    private const int Depth = 64;

    // Any larger exponent is outside the numeric range; clamping keeps the arithmetic finite.
    private const long ExponentClamp = 1_000_000_000_000;

    // PostgreSQL numeric limits, which jsonb applies to every JSON number it stores. Numeric
    // input also refuses an exponent beyond PG_INT32_MAX / 2 (PostgreSQL 16 and later) or of at
    // least that magnitude (earlier versions), whatever its digits; this bound holds for both.
    private const long MaximumIntegerDigits = 131_072;
    private const long MaximumFractionDigits = 16_383;
    private const long MaximumExponent = 1_073_741_822;

    // A read-amplification limit, chosen as policy; every database stores longer numbers. It is
    // how many characters longer than its JSON text a number may be in positional form, which is
    // how a database that stores decimals renders it on every read. 320 is the expansion of
    // double.Epsilon (5E-324), the most of any finite double System.Text.Json writes.
    private const long MaxNumberExpansion = 320;

    /// <summary>
    /// The most nested JSON containers an admitted value can have: 64. A reader of a stored
    /// wrapper around an admitted value allows this depth plus the wrapper's own containers.
    /// </summary>
    public static int MaximumDepth => Depth;

    /// <summary>
    /// Admits a value of at most 64 nested JSON containers whose numbers and strings PostgreSQL
    /// JSONB can store, and in which no object repeats a property name: JSONB keeps only the
    /// last of repeated names, so a value with them would not be stored as admitted. Each number's
    /// positional form, the way JSONB stores and renders it, may be at most 320 characters longer
    /// than its JSON text, which admits every finite <see cref="double"/> and limits what a read
    /// renders from the text a store measured. These rules are fixed. Admission does not bound the value's size; the store that writes it does, with
    /// <see cref="AdmitSize"/>.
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
    /// <returns>
    /// An independently owned copy with the original JSON text. The source document may be
    /// disposed after this call.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="value"/> is undefined, or <paramref name="subject"/> is blank.
    /// </exception>
    /// <exception cref="JsonException">
    /// <paramref name="value"/> contains invalid UTF-8, nests more than 64 containers,
    /// contains a number with more than 131,072 integer digits or 16,383 fraction digits in
    /// positional notation or with an exponent beyond ±1,073,741,822, contains a number whose
    /// positional form is more than 320 characters longer than its JSON text (such as
    /// <c>1e400</c>), contains an escaped NUL
    /// (<c>\u0000</c>) or unpaired surrogate in a string or property name, repeats a property
    /// name within one object at any nesting level, or cannot be parsed as standard JSON. Names
    /// are compared ordinally after decoding escapes, as JSONB compares keys; the message does
    /// not include the name.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The source document was disposed before admission.</exception>
    /// <remarks>Admission assumes a UTF-8 database encoding.</remarks>
    public static JsonElement Admit(JsonElement value, string subject)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        if (value.ValueKind == JsonValueKind.Undefined)
            throw new ArgumentException("Supply a defined JSON value.", nameof(value));

        // The value's bytes in its source document; admission copies them once, when admitted.
        ReadOnlySpan<byte> utf8 = JsonMarshal.GetRawUtf8Value(value);
        // The parser that produced the value does not validate UTF-8 inside strings or names.
        if (!Utf8.IsValid(utf8))
            throw new JsonException($"The {subject} contains invalid UTF-8.");

        RequireStorableTokens(utf8, subject);
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = Depth });
        var admitted = JsonElement.ParseValue(ref reader);
        RequireUniqueProperties(admitted, subject);
        return admitted;
    }

    /// <summary>
    /// Refuses a value whose JSON text is longer than a store's budget. The length is the
    /// number of UTF-8 bytes of the text as given, which is the same for the value on every
    /// database. The check reads only that length and copies nothing.
    /// </summary>
    /// <param name="value">A defined JSON value, admitted or not.</param>
    /// <param name="subject">
    /// The caller-supplied label for a rejected value, such as "message payload". Do not
    /// include the payload or other sensitive data in this label.
    /// </param>
    /// <param name="maximumBytes">
    /// The store's budget: the most UTF-8 bytes of JSON text it writes for one value, such as
    /// <see cref="DefaultMaximumBytes"/>.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="value"/> is undefined, or <paramref name="subject"/> is blank.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumBytes"/> is not positive.</exception>
    /// <exception cref="JsonException">The value's JSON text is longer than <paramref name="maximumBytes"/> bytes.</exception>
    /// <exception cref="ObjectDisposedException">The source document was disposed.</exception>
    public static void AdmitSize(JsonElement value, string subject, int maximumBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        if (value.ValueKind == JsonValueKind.Undefined)
            throw new ArgumentException("Supply a defined JSON value.", nameof(value));

        if (JsonMarshal.GetRawUtf8Value(value).Length > maximumBytes)
            throw new JsonException($"The {subject} exceeds {maximumBytes} bytes of JSON text.");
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

    // Reads every token once. The reader enforces standard JSON and the retained readers'
    // default 64-container depth, even when the producer parsed or serialized its document with
    // a larger limit. A number or string that jsonb cannot store throws when the walk reaches
    // it, before repeated names are compared.
    private static void RequireStorableTokens(ReadOnlySpan<byte> utf8, string subject)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = Depth });
        while (reader.Read())
        {
            if (reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.String)
                RequireStorableString(reader.ValueSpan, subject);
            else if (reader.TokenType == JsonTokenType.Number)
                RequireNumeric(reader.ValueSpan, subject);
        }
    }

    // PostgreSQL text cannot hold NUL, and jsonb accepts an escaped surrogate only as a high-low
    // pair. Unescaped UTF-8 was validated as a whole, so only escapes need checking.
    private static void RequireStorableString(ReadOnlySpan<byte> escaped, string subject)
    {
        for (int index = 0; index < escaped.Length; index++)
        {
            if (escaped[index] != (byte)'\\')
                continue;

            if (escaped[++index] != (byte)'u')
                continue;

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
                index += 6;
                continue;
            }

            if (unit is 0 or (>= 0xD800 and <= 0xDFFF))
                throw new JsonException(
                    $"The {subject} contains an escaped NUL or unpaired surrogate, which PostgreSQL text cannot store."
                );
        }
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

    // PostgreSQL numeric holds a number in positional form: its integer digits without leading
    // zeros, and a scale that is the mantissa's fraction digit count minus the exponent, at
    // least zero. numeric stores at most 131,072 integer digits and a scale of at most 16,383,
    // even for zero, and its input bounds the exponent whatever the digits (see MaximumExponent).
    private static void RequireNumeric(ReadOnlySpan<byte> number, string subject)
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

        // numeric's text: a sign unless zero, the integer digits or "0", then the scale's digits.
        long positional = Math.Max(1, integerPart) + (negative && firstNonZero >= 0 ? 1 : 0);
        if (scale > 0)
            positional += scale + 1;

        if (positional > number.Length + MaxNumberExpansion)
            throw new JsonException(
                $"The {subject} contains a number beyond the read-amplification limit: its positional form is more than {MaxNumberExpansion} characters longer than its JSON text."
            );
    }
}
