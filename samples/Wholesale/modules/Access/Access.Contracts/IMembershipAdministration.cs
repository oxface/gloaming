namespace Gloaming.Samples.Wholesale.Access.Contracts;

// The host establishes trusted actor/Organization context. Access reauthorizes each call.
public interface IMembershipAdministration
{
    Task<OrganizationMembership?> ReadAsync(Guid membershipId, CancellationToken cancellationToken);
    Task<MembershipChangeResult> SuspendAsync(
        MembershipChange change,
        CancellationToken cancellationToken
    );
    Task<MembershipChangeResult> ReactivateAsync(
        MembershipChange change,
        CancellationToken cancellationToken
    );
}
