using System.Security.Claims;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Samples.Messaging.Rendering;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Samples.Messaging.Tests.Fixtures.Inbox;

internal static partial class RenderInboxOperations
{
    internal static void Map(WebApplication app)
    {
        var operations = app.MapGroup("/operations/inbox/dead-letters")
            .RequireAuthorization(RenderOperatorAuthenticationHandler.Permission);
        operations.MapGet("", ListAsync);
        operations.MapGet("/{messageId:guid}", ReadAsync);
        operations.MapPost("/{messageId:guid}/retry", RetryAsync);
    }

    private static async Task<IResult> ListAsync(
        RenderDbContext database,
        IInboxDeadLetters<RenderDbContext> deadLetters,
        int? pageSize,
        string? failureCode,
        string? after,
        CancellationToken cancellation
    )
    {
        try
        {
            await using var transaction = await database.Database.BeginTransactionAsync(
                cancellation
            );
            return Results.Ok(
                await deadLetters.ListAsync(
                    transaction.GetDbTransaction(),
                    RenderExportHandler.Subscription,
                    "exports",
                    new(pageSize ?? 50, failureCode, after),
                    cancellation
                )
            );
        }
        catch (ArgumentException)
        {
            return Results.BadRequest();
        }
    }

    private static async Task<IResult> ReadAsync(
        Guid messageId,
        RenderDbContext database,
        IInboxDeadLetters<RenderDbContext> deadLetters,
        CancellationToken cancellation
    )
    {
        if (messageId == Guid.Empty)
            return Results.BadRequest();

        await using var transaction = await database.Database.BeginTransactionAsync(cancellation);

        var state = await deadLetters.GetAsync(
            transaction.GetDbTransaction(),
            RenderExportHandler.Subscription,
            "exports",
            messageId,
            cancellation
        );
        return state is null ? Results.NotFound() : Results.Ok(state);
    }

    internal sealed record RetryRequest(Guid ExpectedReceiptId, long ExpectedRevision);

    private static async Task<IResult> RetryAsync(
        Guid messageId,
        RetryRequest request,
        ClaimsPrincipal user,
        RenderDbContext database,
        IInboxDeadLetters<RenderDbContext> recovery,
        ILoggerFactory logs,
        CancellationToken cancellation
    )
    {
        if (
            messageId == Guid.Empty
            || request.ExpectedReceiptId == Guid.Empty
            || request.ExpectedRevision < 0
        )
            return Results.BadRequest();

        // Native authorization middleware completed before this endpoint resolves/invokes recovery.
        await using var transaction = await database.Database.BeginTransactionAsync(cancellation);
        var result = await recovery.RetryAsync(
            transaction.GetDbTransaction(),
            RenderExportHandler.Subscription,
            "exports",
            messageId,
            request.ExpectedReceiptId,
            request.ExpectedRevision,
            cancellation
        );
        await transaction.CommitAsync(cancellation);
        var logger = logs.CreateLogger("Rendering.InboxOperations");
        if (logger.IsEnabled(LogLevel.Information))
        {
            string? operatorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
            OperatorRetry(
                logger,
                operatorId,
                messageId,
                request.ExpectedReceiptId,
                request.ExpectedRevision,
                result
            );
        }

        return result == InboxRetryResult.Retried ? Results.NoContent() : Results.Conflict();
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Operator {Operator} requested inbox retry for {MessageId}, receipt {ReceiptId}, at revision {Revision}: {Result}."
    )]
    private static partial void OperatorRetry(
        ILogger logger,
        string? @operator,
        Guid messageId,
        Guid receiptId,
        long revision,
        InboxRetryResult result
    );
}
