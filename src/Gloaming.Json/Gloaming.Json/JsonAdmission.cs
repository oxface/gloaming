using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Unicode;

namespace Gloaming.Json;

/// <summary>
/// Checks JSON values before they are stored, so that every database Gloaming supports can hold
/// them.
/// </summary>
/// <remarks>
/// A reader of a stored value that keeps <c>System.Text.Json</c>'s default depth can parse it
/// too. A store bounds the size of what it writes with <see cref="AdmitSize"/>, in UTF-8 bytes of
/// the value's JSON text.
/// </remarks>
public static class JsonAdmission
{
    /// <summary>
    /// The default budget for the UTF-8 JSON text of one stored value: 1 MiB (1,048,576 bytes).
    /// </summary>
    /// <remarks>
    /// A store that checks its values with <see cref="AdmitSize"/>, such as the outbox, the inbox
    /// or the conversation transcript, uses it unless it is configured with another budget.
    /// </remarks>
    public const int DefaultMaxBytes = 1024 * 1024;

    // Any larger exponent is outside the numeric range; clamping keeps the arithmetic finite.
    private const long ExponentClamp = 1_000_000_000_000;

    // The limits of PostgreSQL's numeric, the strictest number type of the supported databases,
    // which holds every jsonb number (ADR 0034). It also refuses a large exponent whatever the
    // digits; some of its versions refuse the exponent after this one, others the one after that.
    private const long MaxIntegerDigits = 131_072;
    private const long MaxFractionDigits = 16_383;
    private const long MaxExponent = 1_073_741_822;

    // A read-amplification limit, chosen as policy; every database stores longer numbers. It is
    // how many characters longer than its JSON text a number may be in positional form, which is
    // how a database that stores decimals renders it on every read. 320 is the expansion of
    // double.Epsilon (5E-324), the most of any finite double System.Text.Json writes.
    private const long MaxNumberExpansion = 320;

    /// <summary>The most nested JSON containers an admitted value can have: 64.</summary>
    /// <remarks>
    /// A reader of a stored wrapper around an admitted value allows this depth plus the wrapper's
    /// own containers.
    /// </remarks>
    public const int MaxDepth = 64;

    /// <summary>
    /// Returns a copy of a JSON value that every supported database can store, or refuses the
    /// value.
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
    /// <exception cref="ArgumentNullException"><paramref name="subject"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="value"/> is undefined, or <paramref name="subject"/> is blank.
    /// </exception>
    /// <exception cref="JsonException">
    /// <paramref name="value"/> breaks the rule in the remarks. The message names
    /// <paramref name="subject"/>, except for a value that is nested too deeply or is not standard
    /// JSON, where it is the JSON reader's own. It never quotes a property name, a string or a
    /// number.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// The source document was disposed before admission.
    /// </exception>
    /// <remarks>
    /// The value is standard JSON in valid UTF-8 with at most 64 nested containers. No object
    /// repeats a property name; names are compared ordinally after decoding escapes. No string or
    /// name contains an escaped NUL (<c>\u0000</c>) or an unpaired surrogate. A number has at most
    /// 131,072 integer and 16,383 fraction digits when written without an exponent, an exponent
    /// within ±1,073,741,822, and grows by at most 320 characters when written without it. That
    /// last limit is policy: it admits every finite <see cref="double"/> and bounds what a read
    /// renders from a small text. The limits are fixed. Admission does not bound the value's size;
    /// the store that writes it does, with <see cref="AdmitSize"/>.
    /// </remarks>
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
        try
        {
            return JsonElement.Parse(
                utf8,
                new JsonDocumentOptions { MaxDepth = MaxDepth, AllowDuplicateProperties = false }
            );
        }
        catch (JsonException)
        {
            // The token pass has refused every other invalid value. The parser's message names
            // the repeated property, so it is neither repeated nor kept as the inner exception.
            throw new JsonException($"The {subject} repeats a property name within one object.");
        }
    }

    /// <summary>Refuses a value whose JSON text is longer than a store's budget.</summary>
    /// <remarks>
    /// The length is the number of UTF-8 bytes of the text as given, so it is the same for the
    /// value on every database. The check reads only that length and copies nothing.
    /// </remarks>
    /// <param name="value">A defined JSON value, admitted or not.</param>
    /// <param name="subject">
    /// The caller-supplied label for a rejected value, such as "message payload". Do not
    /// include the payload or other sensitive data in this label.
    /// </param>
    /// <param name="maxBytes">
    /// The store's budget: the most UTF-8 bytes of JSON text it writes for one value, such as
    /// <see cref="DefaultMaxBytes"/>.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="subject"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="value"/> is undefined, or <paramref name="subject"/> is blank.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxBytes"/> is not positive.
    /// </exception>
    /// <exception cref="JsonException">
    /// The value's JSON text is longer than <paramref name="maxBytes"/> bytes.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The source document was disposed.</exception>
    public static void AdmitSize(JsonElement value, string subject, int maxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        if (value.ValueKind == JsonValueKind.Undefined)
            throw new ArgumentException("Supply a defined JSON value.", nameof(value));

        if (JsonMarshal.GetRawUtf8Value(value).Length > maxBytes)
            throw new JsonException($"The {subject} exceeds {maxBytes} bytes of JSON text.");
    }

    // This reader holds the default depth even when the producer used a larger one. A number or
    // string that cannot be stored throws here, before the parser compares repeated names.
    private static void RequireStorableTokens(ReadOnlySpan<byte> utf8, string subject)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = MaxDepth });
        while (reader.Read())
        {
            if (reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.String)
                RequireStorableString(reader.ValueSpan, subject);
            else if (reader.TokenType == JsonTokenType.Number)
                RequireNumeric(reader.ValueSpan, subject);
        }
    }

    // Stored text cannot hold NUL everywhere, and an escaped surrogate only as a high-low pair.
    // Unescaped UTF-8 was validated as a whole, so only escapes need checking.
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
                    $"The {subject} contains an escaped NUL or unpaired surrogate, which cannot be stored as text."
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

    // A database that stores decimals holds a number in positional form: its integer digits without
    // leading zeros, and a scale that is the mantissa's fraction digit count minus the exponent,
    // at least zero. The limits on both, and on the exponent, apply even to zero.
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
            integerPart > MaxIntegerDigits
            || scale > MaxFractionDigits
            || Math.Abs(exponent) > MaxExponent
        )
            throw new JsonException(
                $"The {subject} contains a number outside the range that can be stored: more than {MaxIntegerDigits} integer digits or {MaxFractionDigits} fraction digits, or an exponent beyond {MaxExponent}."
            );

        // The positional text: a sign unless zero, the integer digits or "0", then the scale's digits.
        long positional = Math.Max(1, integerPart) + (negative && firstNonZero >= 0 ? 1 : 0);
        if (scale > 0)
            positional += scale + 1;

        if (positional > number.Length + MaxNumberExpansion)
            throw new JsonException(
                $"The {subject} contains a number beyond the read-amplification limit: its positional form is more than {MaxNumberExpansion} characters longer than its JSON text."
            );
    }
}
