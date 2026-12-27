namespace Gloaming.EventReactions.ReactionEvents;

// Consumer-owned events in an assembly that references no package: reactions need no event
// marker, base type or infrastructure dependency on the model.
public sealed record OrderSubmitted(Guid Id, decimal Amount);
