using System.Security.Cryptography;
using System.Text;
using Gloaming.ActorIdentity;
using Gloaming.CommandReceipts;
using Gloaming.EventReactions;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Sales.DraftOrders;

// Stages a command on the Sales transaction its caller began, and leaves save and commit to that
// caller: DraftOrderCommands, and proofs that need to hold the transaction open.
internal sealed class DraftOrderStaging(
    SalesDbContext database,
    IActorContextAccessor actor,
    DraftOrderAuthorization authorization,
    IStockCatalog catalog,
    IEventSink<SalesModule> events,
    [FromKeyedServices(typeof(SalesDbContext))] CommandReceiptStore receipts
)
{
    public async Task<DraftOrderChangeResult> CreateNewAsync(
        CreateNewDraftOrder request,
        CancellationToken cancellationToken
    )
    {
        RequireWriteScope();
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfEqual(request.OperationId, Guid.Empty);
        ArgumentNullException.ThrowIfNull(request.Lines);

        Guid id = Guid.NewGuid();
        var draft = new CreateDraftOrder(
            id,
            request.CustomerId,
            $"DRAFT-{id:N}",
            request.Currency,
            request.TotalLimit,
            request.Lines.ToArray()
        );
        DraftOrderAggregate candidate;
        try
        {
            candidate = DraftOrderAggregate.Create(draft);
        }
        catch (OrderLimitExceededException exception)
        {
            return new DraftOrderChangeResult.LimitExceeded(exception.Limit, exception.Requested);
        }
        catch (DraftLineLimitExceededException exception)
        {
            return new DraftOrderChangeResult.LineLimitExceeded(
                exception.Maximum,
                exception.Requested
            );
        }
        catch (ArgumentException)
        {
            return new DraftOrderChangeResult.Invalid();
        }

        // Keep Organization as the receipt's tenant key. Use a bounded namespace for
        // the stable application user, not the login provider or a caller-supplied identity.
        string creator = actor.Current.Actor.Id!.Value;
        string creatorHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(creator)));
        string input = SalesCommandReceipts.Input(
            new
            {
                draft.CustomerId,
                draft.Currency,
                draft.TotalLimit,
                Lines = draft.Lines.Select(line => new
                {
                    line.Id,
                    line.Sku,
                    line.Quantity,
                    line.UnitPrice,
                }),
            }
        );
        var receipt = await SalesCommandReceipts.AcquireAsync<DraftOrder>(
            receipts,
            database,
            $"create-draft:v1:{creatorHash}",
            request.OperationId,
            input,
            cancellationToken
        );
        if (receipt.Result is { } retained)
        {
            return await authorization.IsAllowedAsync(
                retained.Id,
                DraftOrderAction.Edit,
                cancellationToken
            )
                ? new DraftOrderChangeResult.Changed(retained)
                : new DraftOrderChangeResult.NotFound();
        }

        if (
            !await database.Customers.AnyAsync(
                row => row.Id == candidate.CustomerId,
                cancellationToken
            )
        )
            return new DraftOrderChangeResult.CustomerNotFound();

        var missing = await MissingSkuAsync(
            candidate.Lines.Select(line => line.Sku),
            cancellationToken
        );
        if (missing is not null)
            return new DraftOrderChangeResult.UnknownSku(missing);

        database.DraftOrders.Add(DraftOrderRow.Create(database.RequiredOrganizationKey, candidate));
        database.DraftOrderGrants.Add(
            new DraftOrderGrantRow
            {
                OrganizationKey = database.RequiredOrganizationKey,
                OrderId = candidate.Id,
                SubjectKind = ActorKind.Human,
                SubjectKey = creator,
                Permission = DraftOrderAction.Edit,
            }
        );
        var proposed = candidate.ToView();
        await receipt.RetainAsync(proposed, cancellationToken);
        return new DraftOrderChangeResult.Changed(proposed);
    }

    public async Task<DraftOrderChangeResult> ChangeLinesAsync(
        ChangeDraftOrderLines request,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfEqual(request.Id, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.ExpectedVersion, 1);
        ArgumentOutOfRangeException.ThrowIfEqual(request.ExpectedVersion, long.MaxValue);
        ArgumentNullException.ThrowIfNull(request.Changes);

        DraftOrderLineChange[] changes = request.Changes.ToArray();
        ArgumentOutOfRangeException.ThrowIfLessThan(changes.Length, 1);

        RequireWriteScope();

        var row = await authorization
            .Allowed(DraftOrderAction.Edit)
            .Include(value => value.Lines)
            .AsSingleQuery()
            .SingleOrDefaultAsync(value => value.Id == request.Id, cancellationToken);
        if (row is null)
            return new DraftOrderChangeResult.NotFound();

        if (row.Version != request.ExpectedVersion)
            return new DraftOrderChangeResult.Conflict();

        if (row.IsSubmitted)
            return new DraftOrderChangeResult.AlreadySubmitted();

        // Loaded outside the try: only the requested changes can be invalid input.
        var loaded = row.ToAggregate();
        DraftOrderAggregate candidate;
        try
        {
            candidate = loaded.ChangeLines(changes);
        }
        catch (OrderLimitExceededException exception)
        {
            return new DraftOrderChangeResult.LimitExceeded(exception.Limit, exception.Requested);
        }
        catch (DraftLineLimitExceededException exception)
        {
            return new DraftOrderChangeResult.LineLimitExceeded(
                exception.Maximum,
                exception.Requested
            );
        }
        catch (ArgumentException)
        {
            return new DraftOrderChangeResult.Invalid();
        }

        var existing = row.Lines.ToDictionary(line => line.Id);
        var missing = await MissingSkuAsync(
            candidate.Lines.Where(line => !existing.ContainsKey(line.Id)).Select(line => line.Sku),
            cancellationToken
        );
        if (missing is not null)
            return new DraftOrderChangeResult.UnknownSku(missing);

        row.Version = candidate.Version;
        database.Entry(row).Property(value => value.Version).OriginalValue =
            request.ExpectedVersion;
        foreach (
            var removed in row
                .Lines.Where(line => candidate.Lines.All(value => value.Id != line.Id))
                .ToArray()
        )
        {
            row.Lines.Remove(removed);
            database.DraftOrderLines.Remove(removed);
        }

        foreach (var line in candidate.Lines)
        {
            if (existing.TryGetValue(line.Id, out var saved))
            {
                saved.Quantity = line.Quantity;
                saved.UnitPrice = line.Price.Amount;
            }
            else
            {
                var added = DraftOrderLineRow.Create(row, line);
                row.Lines.Add(added);
                database.DraftOrderLines.Add(added);
            }
        }

        return new DraftOrderChangeResult.Changed(candidate.ToView());
    }

    public async Task<DraftOrderChangeResult> SubmitAsync(
        SubmitDraftOrder request,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfEqual(request.Id, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.ExpectedVersion, 1);
        ArgumentOutOfRangeException.ThrowIfEqual(request.ExpectedVersion, long.MaxValue);

        RequireWriteScope();

        var row = await authorization
            .Allowed(DraftOrderAction.Edit)
            .Include(value => value.Lines)
            .AsSingleQuery()
            .SingleOrDefaultAsync(value => value.Id == request.Id, cancellationToken);
        if (row is null)
            return new DraftOrderChangeResult.NotFound();

        const string operation = "submit-draft";
        string input = SalesCommandReceipts.Input(new { request.Id, request.ExpectedVersion });
        var receipt = request.OperationId is { } operationId
            ? await SalesCommandReceipts.AcquireAsync<DraftOrder>(
                receipts,
                database,
                operation,
                operationId,
                input,
                cancellationToken
            )
            : null;
        if (receipt?.Result is { } retained)
            return new DraftOrderChangeResult.Changed(retained);

        if (row.Version != request.ExpectedVersion)
            return new DraftOrderChangeResult.Conflict();

        if (row.IsSubmitted)
            return new DraftOrderChangeResult.AlreadySubmitted();

        var (candidate, submitted) = row.ToAggregate().Submit();
        row.Version = candidate.Version;
        row.IsSubmitted = candidate.IsSubmitted;
        events.Raise(submitted);
        if (receipt is not null)
            await receipt.RetainAsync(candidate.ToView(), cancellationToken);

        return new DraftOrderChangeResult.Changed(candidate.ToView());
    }

    private void RequireWriteScope()
    {
        database.RequireOrganization();
        if (actor.Current.Actor.Kind != ActorKind.Human)
            throw new InvalidOperationException("Draft mutations require an admitted human actor.");

        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException(
                "Start the owning Sales transaction before staging a draft."
            );
    }

    private async Task<string?> MissingSkuAsync(
        IEnumerable<string> skus,
        CancellationToken cancellationToken
    )
    {
        string[] wanted = skus.Distinct(StringComparer.Ordinal).ToArray();
        if (wanted.Length == 0)
            return null;

        var found = await catalog.ReadManyAsync(wanted, cancellationToken);
        return wanted
            .Except(found.Select(stock => stock.Sku), StringComparer.Ordinal)
            .FirstOrDefault();
    }
}
