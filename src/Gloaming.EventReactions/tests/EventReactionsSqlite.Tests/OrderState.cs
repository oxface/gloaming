namespace Gloaming.EventReactions.Sqlite.Tests;

public sealed record OrderState(Guid Id, decimal Amount, bool Submitted, long Version);
