using Gloaming.CommandReceipts.EntityFrameworkCore.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.CommandReceipts.EntityFrameworkCoreSqlite.Tests;

// What the SQLite mapping refuses, and the mappings of the other databases don't.
public sealed class MappingRefusalTests
{
    [Fact]
    public void MappedTable_InAContextWithoutUseSqliteStrictTables_IsRejected()
    {
        using var context = new WithoutTheCall();

        var failure = Assert.Throws<InvalidOperationException>(() => context.Model);

        Assert.Contains("UseSqliteStrictTables()", failure.Message, StringComparison.Ordinal);
    }

    // EF's provider leaves a schema out of its SQL, so the table would silently be in main.
    [Fact]
    public void MappedTable_InAnotherDatabase_IsRejected()
    {
        Assert.Throws<ArgumentException>("schema", () =>
            new ModelBuilder().ConfigureSqliteCommandReceiptTable("app")
        );
    }

    [Fact]
    public void MappedTable_UnderANameThatSqliteReserves_IsRejected()
    {
        Assert.Throws<ArgumentException>("table", () =>
            new ModelBuilder().ConfigureSqliteCommandReceiptTable("main", "SQLite_receipts")
        );
    }

    private sealed class WithoutTheCall : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseSqlite("Data Source=:memory:");

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.ConfigureSqliteCommandReceiptTable("main");
    }
}
