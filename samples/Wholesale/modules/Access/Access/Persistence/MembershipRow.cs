using Gloaming.Samples.Wholesale.Access.Contracts;

namespace Gloaming.Samples.Wholesale.Access.Persistence;

internal sealed class MembershipRow
{
    public Guid Id { get; init; }
    public required string OrganizationId { get; init; }
    public required string UserId { get; init; }
    public MembershipStatus Status { get; set; }
    public long Revision { get; set; } = 1;
    public bool CanAdministerMemberships { get; set; }
}
