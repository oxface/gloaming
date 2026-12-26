namespace Gloaming.CommandReceipts;

/// <summary>
/// The result of a command as the consumer encoded it, with the version of that encoding.
/// </summary>
/// <remarks>Immutable. The store reads nothing into the text.</remarks>
public sealed record CommandReceiptContent
{
    /// <summary>Creates a result from its format version and its text.</summary>
    /// <remarks>
    /// The library stores the text without choosing a serializer or giving it a meaning. The
    /// payload must be well-formed UTF-16 with no NUL, so that every store returns it exactly. The
    /// store that retains it checks its size.
    /// </remarks>
    /// <param name="formatVersion">The consumer's version of the encoding, from 1.</param>
    /// <param name="payload">The encoded result.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="formatVersion"/> is less than 1.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="payload"/> contains NUL or is not well-formed UTF-16.
    /// </exception>
    public CommandReceiptContent(int formatVersion, string payload)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(formatVersion, 1);
        ArgumentNullException.ThrowIfNull(payload);
        CommandReceiptRules.RequireStorable(payload, nameof(payload));

        FormatVersion = formatVersion;
        Payload = payload;
    }

    /// <summary>The consumer's version of the payload's encoding.</summary>
    /// <remarks>
    /// A version the consumer does not know must not lead it to run the command again.
    /// </remarks>
    public int FormatVersion { get; }

    /// <summary>The stored business result, or a reference to it.</summary>
    /// <remarks>It is not a snapshot of an HTTP response.</remarks>
    public string Payload { get; }

    /// <summary>Names the format without the payload.</summary>
    /// <returns>The type name and the format version.</returns>
    public override string ToString() =>
        $"{nameof(CommandReceiptContent)} {{ {nameof(FormatVersion)} = {FormatVersion} }}";
}
