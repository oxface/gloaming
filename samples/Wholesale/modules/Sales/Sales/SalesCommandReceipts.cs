using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gloaming.CommandReceipts;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Samples.Wholesale.Sales;

// Sales owns its payload meanings/readers and translates the technical conflict at its Contract boundary.
internal static class SalesCommandReceipts
{
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        Converters =
        {
            new JsonStringEnumConverter<StockReservationOrderStatus>(allowIntegerValues: false),
        },
    };

    internal static string Input<T>(T value) => JsonSerializer.Serialize(value, Json);

    // Runs on the transaction the caller began through the context, so the receipt commits and
    // rolls back with the saved business changes and the row-security setting applies to it.
    internal static async Task<SalesCommandReceipt<TResult>> AcquireAsync<TResult>(
        CommandReceiptStore receipts,
        SalesDbContext database,
        string operation,
        Guid operationId,
        string input,
        CancellationToken cancellationToken
    )
        where TResult : class
    {
        var transaction = database.Database.CurrentTransaction?.GetDbTransaction()
            ?? throw new InvalidOperationException(
                "Begin the Sales command's transaction through its context."
            );
        var key = new CommandReceiptKey(database.RequiredOrganizationKey, operation, operationId);
        try
        {
            var retained = await receipts.AcquireAsync(transaction, key, input, cancellationToken);
            return new(receipts, transaction, key, input, retained);
        }
        catch (Gloaming.CommandReceipts.CommandReceiptConflictException)
        {
            throw new Contracts.CommandReceiptConflictException();
        }
    }

    internal sealed class SalesCommandReceipt<TResult>
        where TResult : class
    {
        private readonly CommandReceiptStore _receipts;
        private readonly DbTransaction _transaction;
        private readonly CommandReceiptKey _key;
        private readonly string _input;

        internal SalesCommandReceipt(
            CommandReceiptStore receipts,
            DbTransaction transaction,
            CommandReceiptKey key,
            string input,
            CommandReceiptContent? retained
        )
        {
            _receipts = receipts;
            _transaction = transaction;
            _key = key;
            _input = input;
            if (retained is null)
                return;

            if (retained.FormatVersion != 1)
                throw new InvalidOperationException(
                    "Unsupported Sales command receipt format; use a compatible reader."
                );

            Result = JsonSerializer.Deserialize<TResult>(retained.Payload, Json)
                ?? throw new InvalidOperationException(
                    "A Sales command receipt requires a retained result."
                );
        }

        internal TResult? Result { get; }

        internal Task RetainAsync(TResult result, CancellationToken cancellationToken) =>
            _receipts.RetainAsync(
                _transaction,
                _key,
                _input,
                new(1, JsonSerializer.Serialize(result, Json)),
                cancellationToken
            );
    }
}
