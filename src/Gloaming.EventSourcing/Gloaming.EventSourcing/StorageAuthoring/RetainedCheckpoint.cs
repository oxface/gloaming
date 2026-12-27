namespace Gloaming.EventSourcing.StorageAuthoring;

/// <summary>A generation's stored checkpoint, as a database package's step returns it to
/// <see cref="EventFeed"/>.</summary>
/// <param name="DefinitionId">The stored definition identifier of the reducer.</param>
/// <param name="Cursor">The stored cursor value.</param>
public sealed record RetainedCheckpoint(string DefinitionId, string Cursor);
