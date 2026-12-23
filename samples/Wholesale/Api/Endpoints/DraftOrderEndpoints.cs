using System.Text.Json.Serialization;
using Gloaming.Samples.Wholesale.Api.HttpIntegration;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Gloaming.Samples.Wholesale.Api.Endpoints;

public static class DraftOrderEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints, string pattern)
    {
        endpoints.MapGet(pattern, SearchAsync).RequireAuthorization();
        endpoints.MapGet(pattern + "/{draftId:guid}", ReadAsync).RequireAuthorization();
        endpoints
            .MapPost(pattern, CreateAsync)
            .RequireAuthorization()
            .AddEndpointFilter<ValidateAntiforgeryFilter>();
        endpoints
            .MapPost(pattern + "/{draftId:guid}/submit", SubmitAsync)
            .RequireAuthorization()
            .AddEndpointFilter<ValidateAntiforgeryFilter>();
        endpoints
            .MapPut(pattern + "/{draftId:guid}/lines", ChangeLinesAsync)
            .RequireAuthorization()
            .AddEndpointFilter<ValidateAntiforgeryFilter>();
    }

    private static async Task<
        Results<Ok<DraftOrder>, ProblemHttpResult, ValidationProblem>
    > CreateAsync(CreateDraft request, DraftOrderEdits edits, CancellationToken cancellationToken)
    {
        if (request.OperationId == Guid.Empty || request.Lines is null)
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest);

        return Result(
            await edits.CreateAsync(
                new(
                    request.OperationId,
                    request.CustomerId,
                    request.Currency,
                    request.TotalLimit,
                    request.Lines
                ),
                cancellationToken
            )
        );
    }

    // Mutations authorize once: the Sales command loads the draft only through the caller's Edit
    // grant, inside the transaction that saves the change, and reports anything else as not found.
    private static async Task<
        Results<Ok<DraftOrder>, ProblemHttpResult, ValidationProblem>
    > SubmitAsync(
        Guid draftId,
        SubmitDraft edit,
        DraftOrderEdits edits,
        CancellationToken cancellationToken
    )
    {
        if (
            draftId == Guid.Empty
            || edit.ExpectedVersion < 1
            || edit.ExpectedVersion == long.MaxValue
            || edit.OperationId == Guid.Empty
        )
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest);

        return Result(
            await edits.SubmitAsync(
                new(draftId, edit.ExpectedVersion, edit.OperationId),
                cancellationToken
            )
        );
    }

    private static async Task<
        Results<Ok<DraftOrder>, ProblemHttpResult, ValidationProblem>
    > ChangeLinesAsync(
        Guid draftId,
        DraftLinesEdit edit,
        DraftOrderEdits edits,
        CancellationToken cancellationToken
    )
    {
        if (
            draftId == Guid.Empty
            || edit.ExpectedVersion < 1
            || edit.ExpectedVersion == long.MaxValue
            || edit.Add is null
            || edit.Change is null
            || edit.Remove is null
            || edit.Add.Length + edit.Change.Length + edit.Remove.Length == 0
        )
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest);

        DraftOrderLineChange[] changes =
        [
            .. edit.Add.Select(line => (DraftOrderLineChange)new DraftOrderLineChange.Add(line)),
            .. edit.Change.Select(line => new DraftOrderLineChange.Change(
                line.LineId,
                line.Quantity,
                line.UnitPrice
            )),
            .. edit.Remove.Select(id => new DraftOrderLineChange.Remove(id)),
        ];
        return Result(
            await edits.ChangeAsync(new(draftId, edit.ExpectedVersion, changes), cancellationToken)
        );
    }

    private static Results<Ok<DraftOrder>, ProblemHttpResult, ValidationProblem> Result(
        DraftOrderChangeResult result
    ) =>
        result switch
        {
            DraftOrderChangeResult.Changed changed => TypedResults.Ok(changed.Proposed),
            DraftOrderChangeResult.NotFound => TypedResults.Problem(
                statusCode: StatusCodes.Status404NotFound
            ),
            DraftOrderChangeResult.CustomerNotFound
            or DraftOrderChangeResult.UnknownSku
            or DraftOrderChangeResult.Invalid => TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest
            ),
            DraftOrderChangeResult.LineLimitExceeded exceeded => TypedResults.ValidationProblem(
                new Dictionary<string, string[]>
                {
                    ["lines"] = [$"A draft can contain at most {exceeded.Maximum} lines."],
                }
            ),
            DraftOrderChangeResult.Conflict
            or DraftOrderChangeResult.AlreadySubmitted
            or DraftOrderChangeResult.LimitExceeded => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict
            ),
            DraftOrderChangeResult.AllowanceUnavailable unavailable => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "No order allowance exists for the draft currency.",
                detail: $"The customer has no {unavailable.Currency} order allowance."
            ),
            _ => throw new InvalidOperationException("Unexpected draft operation outcome."),
        };

    private static async Task<Results<Ok<DraftOrderPage>, ProblemHttpResult>> SearchAsync(
        IDraftOrderQueries queries,
        SalesReadTransaction transactions,
        string? customerNameContains,
        string? currency,
        decimal? minimumTotal,
        int? offset,
        int? limit,
        CancellationToken cancellationToken
    )
    {
        var search = new SearchDraftOrders(
            customerNameContains,
            currency,
            minimumTotal,
            offset ?? 0,
            limit ?? 20
        );
        if (!search.IsValid)
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest);

        await using var transaction = await transactions.BeginAsync(cancellationToken);
        return TypedResults.Ok(await queries.SearchAsync(search, cancellationToken));
    }

    private static async Task<Results<Ok<DraftOrder>, ProblemHttpResult>> ReadAsync(
        Guid draftId,
        HttpContext http,
        IAuthorizationService authorization,
        IDraftOrderQueries queries,
        SalesReadTransaction transactions,
        CancellationToken cancellationToken
    )
    {
        if (draftId == Guid.Empty)
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest);

        await using var transaction = await transactions.BeginAsync(cancellationToken);
        // Kept on purpose: the one route that shows native resource-based authorization
        // (IAuthorizationService with a handler over the module's grant check). The module read
        // below filters by the same grant, so the two agree; mutations authorize only inside
        // their module call.
        var decision = await authorization.AuthorizeAsync(
            http.User,
            new DraftOrderResource(draftId, cancellationToken),
            [new DraftOrderRequirement(DraftOrderAction.Read)]
        );
        if (!decision.Succeeded)
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);

        var draft = await queries.ReadAsync(draftId, cancellationToken);
        return draft is null
            ? TypedResults.Problem(statusCode: StatusCodes.Status404NotFound)
            : TypedResults.Ok(draft);
    }
}

public sealed record DraftOrderLineEdit(Guid LineId, decimal Quantity, decimal UnitPrice);

public sealed record SubmitDraft(long ExpectedVersion, Guid? OperationId = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CreateDraft(
    Guid OperationId,
    Guid CustomerId,
    string Currency,
    decimal TotalLimit,
    DraftOrderLine[] Lines
);

public sealed record DraftLinesEdit(
    long ExpectedVersion,
    DraftOrderLine[] Add,
    DraftOrderLineEdit[] Change,
    Guid[] Remove
);
