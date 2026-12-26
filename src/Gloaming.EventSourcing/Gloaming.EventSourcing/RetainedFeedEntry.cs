namespace Gloaming.EventSourcing;

/// <summary>One retained feed entry a read step returned. Exchanged between
/// <see cref="EventFeed"/> and its database packages' steps.</summary>
/// <param name="Position">The entry's feed position.</param>
/// <param name="Source">The source name.</param>
/// <param name="StreamKey">The stream key's stored JSON text.</param>
/// <param name="Version">The stream version.</param>
/// <param name="EventKey">The event key's stored JSON text.</param>
/// <param name="Envelope">The envelope's stored JSON text, or null when the page bounds hold the
/// entry back.</param>
/// <param name="EnvelopeBytes">The stored envelope's UTF-8 length.</param>
public sealed record RetainedFeedEntry(
    long Position,
    string Source,
    string StreamKey,
    long Version,
    string EventKey,
    string? Envelope,
    long EnvelopeBytes
)
{
    /// <summary>Names the entry without its keys or envelope.</summary>
    /// <returns>The feed position, source name, stream version and envelope size.</returns>
    public override string ToString() =>
        $"{nameof(RetainedFeedEntry)} {{ {nameof(Position)} = {Position}, {nameof(Source)} = {Source}, {nameof(Version)} = {Version}, {nameof(EnvelopeBytes)} = {EnvelopeBytes} }}";
}
