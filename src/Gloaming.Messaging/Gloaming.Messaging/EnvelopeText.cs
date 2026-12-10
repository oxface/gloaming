using System.Buffers;

namespace Gloaming.Messaging;

// Envelope text that durable providers bind to PostgreSQL text columns.
internal static class EnvelopeText
{
    // W3C requires vendors to propagate at least this much tracestate.
    private const int MaximumTraceStateLength = 512;

    private static readonly SearchValues<char> LowerHex = SearchValues.Create("0123456789abcdef");

    // Business metadata is never rewritten: text that PostgreSQL cannot store is rejected.
    internal static void RequireStorable(string? value, string parameterName)
    {
        if (value is not null && value.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException(
                "Envelope text cannot contain NUL characters, which PostgreSQL text cannot store.",
                parameterName
            );
    }

    // Diagnostic context never rejects business work. A parent is kept only in the 55-character
    // W3C form that native ActivityContext parsing accepts, and its state only alongside it.
    internal static (string? Parent, string? State) TraceContext(string? parent, string? state)
    {
        if (!IsTraceParent(parent))
            return (null, null);

        return (parent, IsTraceState(state) ? state : null);
    }

    // version "-" trace-id "-" parent-id "-" flags in lowercase hex. Version ff and all-zero
    // identifiers are invalid.
    private static bool IsTraceParent(string? value)
    {
        if (value is not { Length: 55 } || value[2] != '-' || value[35] != '-' || value[52] != '-')
            return false;

        var text = value.AsSpan();
        return IsLowerHex(text[..2])
            && !text[..2].SequenceEqual("ff")
            && IsLowerHex(text[3..35])
            && text[3..35].ContainsAnyExcept('0')
            && IsLowerHex(text[36..52])
            && text[36..52].ContainsAnyExcept('0')
            && IsLowerHex(text[53..]);
    }

    // Otherwise opaque: list syntax belongs to the tracing system that interprets it. The
    // header's character set is printable ASCII plus tab whitespace.
    private static bool IsTraceState(string? value)
    {
        if (value is not { Length: <= MaximumTraceStateLength })
            return false;

        foreach (char character in value)
            if (character != '\t' && character is < ' ' or > '~')
                return false;

        return true;
    }

    private static bool IsLowerHex(ReadOnlySpan<char> value) => !value.ContainsAnyExcept(LowerHex);
}
