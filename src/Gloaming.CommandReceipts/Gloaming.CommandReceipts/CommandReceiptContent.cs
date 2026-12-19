namespace Gloaming.CommandReceipts;

/// <summary>Opaque, immutable consumer result with an explicitly selected reader version.</summary>
public sealed record CommandReceiptContent
{
    /// <summary>The library stores text without selecting a serializer or payload semantics.
    /// The payload must be well-formed UTF-16 with no NUL, so that every store returns it
    /// exactly, and its UTF-8 form at most <see cref="CommandReceiptStore.MaxTextBytes"/>
    /// bytes.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="formatVersion"/> is less
    /// than 1.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="payload"/> contains NUL, is not
    /// well-formed UTF-16 or exceeds <see cref="CommandReceiptStore.MaxTextBytes"/>.</exception>
    public CommandReceiptContent(int formatVersion, string payload)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(formatVersion, 1);
        ArgumentNullException.ThrowIfNull(payload);
        CommandReceiptRules.ValidateText(payload, nameof(payload));

        FormatVersion = formatVersion;
        Payload = payload;
    }

    /// <summary>Consumer-owned format identity; unknown versions must not cause re-execution.</summary>
    public int FormatVersion { get; }

    /// <summary>Retained business result or reference, not an HTTP response snapshot.</summary>
    public string Payload { get; }
}
