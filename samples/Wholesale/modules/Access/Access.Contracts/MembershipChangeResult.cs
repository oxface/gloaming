namespace Gloaming.Samples.Wholesale.Access.Contracts;

public abstract record MembershipChangeResult
{
    public sealed record Changed(OrganizationMembership Membership) : MembershipChangeResult;

    public sealed record AlreadyInRequestedState(OrganizationMembership Membership)
        : MembershipChangeResult;

    public sealed record NotFound : MembershipChangeResult;

    public sealed record Conflict : MembershipChangeResult;

    public sealed record SelfSuspensionNotAllowed : MembershipChangeResult;

    public sealed record LastAdministrator : MembershipChangeResult;
}
