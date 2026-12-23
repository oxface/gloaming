using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Api.HttpIntegration;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Gloaming.Samples.Wholesale.Api.Endpoints;

public static class MembershipEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints, string pattern)
    {
        endpoints.MapGet(pattern, ReadAsync).RequireAuthorization();
        endpoints
            .MapPost(pattern + "/suspend", SuspendAsync)
            .RequireAuthorization()
            .AddEndpointFilter<ValidateAntiforgeryFilter>();
        endpoints
            .MapPost(pattern + "/reactivate", ReactivateAsync)
            .RequireAuthorization()
            .AddEndpointFilter<ValidateAntiforgeryFilter>();
    }

    private static async Task<Results<Ok<OrganizationMembership>, ProblemHttpResult>> ReadAsync(
        Guid membershipId,
        IMembershipAdministration administration,
        CancellationToken cancellationToken
    )
    {
        if (membershipId == Guid.Empty)
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest);

        OrganizationMembership? result = await administration.ReadAsync(
            membershipId,
            cancellationToken
        );
        return result is null
            ? TypedResults.Problem(statusCode: StatusCodes.Status404NotFound)
            : TypedResults.Ok(result);
    }

    private static Task<Results<Ok<OrganizationMembership>, ProblemHttpResult>> SuspendAsync(
        Guid membershipId,
        MembershipEdit edit,
        IMembershipAdministration administration,
        CancellationToken cancellationToken
    ) => ChangeAsync(membershipId, edit, administration.SuspendAsync, cancellationToken);

    private static Task<Results<Ok<OrganizationMembership>, ProblemHttpResult>> ReactivateAsync(
        Guid membershipId,
        MembershipEdit edit,
        IMembershipAdministration administration,
        CancellationToken cancellationToken
    ) => ChangeAsync(membershipId, edit, administration.ReactivateAsync, cancellationToken);

    private static async Task<Results<Ok<OrganizationMembership>, ProblemHttpResult>> ChangeAsync(
        Guid membershipId,
        MembershipEdit edit,
        Func<MembershipChange, CancellationToken, Task<MembershipChangeResult>> change,
        CancellationToken cancellationToken
    )
    {
        if (
            membershipId == Guid.Empty
            || edit.ExpectedRevision < 1
            || edit.ExpectedRevision == long.MaxValue
        )
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest);

        var result = await change(
            new MembershipChange(membershipId, edit.ExpectedRevision),
            cancellationToken
        );
        return result switch
        {
            MembershipChangeResult.Changed changed => TypedResults.Ok(changed.Membership),
            MembershipChangeResult.AlreadyInRequestedState unchanged => TypedResults.Ok(
                unchanged.Membership
            ),
            MembershipChangeResult.NotFound => TypedResults.Problem(
                statusCode: StatusCodes.Status404NotFound
            ),
            MembershipChangeResult.Conflict => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict
            ),
            MembershipChangeResult.SelfSuspensionNotAllowed => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Self-suspension is not allowed."
            ),
            MembershipChangeResult.LastAdministrator => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Keep an active membership administrator."
            ),
            _ => throw new InvalidOperationException("Unknown membership change outcome."),
        };
    }
}

public sealed record MembershipEdit(long ExpectedRevision);
