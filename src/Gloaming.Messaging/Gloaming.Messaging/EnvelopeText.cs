using System.Buffers;
using System.Text.Json;
using Gloaming.Json;

namespace Gloaming.Messaging;

// What both envelopes check alike at construction.
internal static class EnvelopeText
{
    // W3C requires vendors to propagate at least this much tracestate.
    private const int MaxTraceStateLength = 512;

    private static readonly SearchValues<char> LowerHex = SearchValues.Create("0123456789abcdef");

    internal static void AdmitOptional(string? value, string paramName)
    {
        if (value is null)
            return;

        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        TextAdmission.Admit(value, paramName);
    }

    // The constructors' name for the payload, which the refusal reports. The returned clone is
    // independent of the lifetime of the caller's JsonDocument.
    internal static JsonElement AdmitPayload(JsonElement payload, string nullRefusal)
    {
        if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            throw new ArgumentException(nullRefusal, nameof(payload));

        return JsonAdmission.Admit(payload, "message payload");
    }

    // Diagnostic context never rejects business work. A parent is kept only in the 55-character
    // W3C form that .NET's ActivityContext parsing accepts, and its state only alongside it.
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
        if (value is not { Length: <= MaxTraceStateLength })
            return false;

        foreach (char character in value)
            if (character != '\t' && character is < ' ' or > '~')
                return false;

        return true;
    }

    private static bool IsLowerHex(ReadOnlySpan<char> value) => !value.ContainsAnyExcept(LowerHex);
}
