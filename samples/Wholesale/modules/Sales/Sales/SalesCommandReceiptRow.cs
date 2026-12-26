using System.Linq.Expressions;
using Gloaming.Tenancy.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.Sales;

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
