using System.Data.Common;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gloaming.CommandReceipts;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.EntityFrameworkCore;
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
        private readonly CommandReceiptStore receipts;
        private readonly DbTransaction transaction;
        private readonly CommandReceiptKey key;
        private readonly string input;

        internal SalesCommandReceipt(
            CommandReceiptStore receipts,
            DbTransaction transaction,
            CommandReceiptKey key,
            string input,
            CommandReceiptContent? retained
        )
        {
            this.receipts = receipts;
            this.transaction = transaction;
            this.key = key;
            this.input = input;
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
            receipts.RetainAsync(
                transaction,
                key,
                input,
                new(1, JsonSerializer.Serialize(result, Json)),
                cancellationToken
            );
    }
}

// Sales maps the receipt table in its own model only so that its migration creates the table and
// its row-security selection covers it. The columns are those of the store's CreateTableSql(); no
// Sales code reads or writes the rows through EF.
internal sealed class SalesCommandReceiptRow
{
    public string ScopeKey { get; private set; } = null!;

    public string Operation { get; private set; } = null!;

    public Guid OperationId { get; private set; }

    public int FormatVersion { get; private set; }

    public string Input { get; private set; } = null!;

    public string Result { get; private set; } = null!;

    internal static void Configure(ModelBuilder model, Expression<Func<string>> organization)
    {
        var row = model.Entity<SalesCommandReceiptRow>();
        row.ToTable("command_receipts", "sales", table =>
            table.HasCheckConstraint("ck_command_receipt_format", "format_version > 0")
        );
        row.HasKey(value => new
        {
            value.ScopeKey,
            value.Operation,
            value.OperationId,
        });
        row.Property(value => value.ScopeKey)
            .HasColumnName("scope_key")
            .HasMaxLength(256)
            .UseCollation("C");
        row.Property(value => value.Operation)
            .HasColumnName("operation")
            .HasMaxLength(128)
            .UseCollation("C");
        row.Property(value => value.OperationId)
            .HasColumnName("operation_id")
            .ValueGeneratedNever();
        row.Property(value => value.FormatVersion).HasColumnName("format_version");
        row.Property(value => value.Input).HasColumnName("input").HasColumnType("text");
        row.Property(value => value.Result).HasColumnName("result").HasColumnType("text");
        row.HasTenantOwnership(value => value.ScopeKey, organization);
    }
}
