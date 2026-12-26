namespace Gloaming.EventReactions.Behaviour;

public sealed record OrderState(Guid Id, decimal Amount, bool Submitted, long Version);
