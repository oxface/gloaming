namespace Gloaming.EventSourcing;

/// <summary>A generation's retained checkpoint. Exchanged between <see cref="EventFeed"/> and its
/// database packages' steps.</summary>
/// <param name="DefinitionId">The retained reducer definition identity.</param>
/// <param name="Cursor">The retained cursor value.</param>
public sealed record RetainedCheckpoint(string DefinitionId, string Cursor);
