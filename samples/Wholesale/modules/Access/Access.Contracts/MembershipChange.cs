namespace Gloaming.Samples.Wholesale.Access.Contracts;

public sealed record MembershipChange(Guid MembershipId, long ExpectedRevision);
