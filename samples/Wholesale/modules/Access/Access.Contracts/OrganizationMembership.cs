namespace Gloaming.Samples.Wholesale.Access.Contracts;

public sealed record OrganizationMembership(
    Guid Id,
    UserId User,
    MembershipStatus Status,
    long Revision,
    bool CanAdministerMemberships
);
