namespace Gloaming.EventReactions.ReactionFacts;

// Consumer-owned facts in an assembly that references no package: reactions need no event
// marker, base type or infrastructure dependency on the model.
public sealed record OrderSubmitted(Guid Id, decimal Amount);

public sealed record AllowanceAllocated(Guid Id, decimal Amount);

public sealed record OrderDeleted(Guid Id, decimal Amount);
