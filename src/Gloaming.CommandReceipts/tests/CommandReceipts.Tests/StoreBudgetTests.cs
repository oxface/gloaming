using System.Data.Common;

namespace Gloaming.CommandReceipts.Tests;

// The rule every store takes from its base. That each database's store passes its budget on is
// proved by the shared receipt and registration behaviours.
public sealed class StoreBudgetTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void TextBudget_ZeroOrNegative_IsRejectedNamingItsParameter(int maxTextBytes) =>
        Assert.Equal(
            "maxTextBytes",
            Assert.Throws<ArgumentOutOfRangeException>(() => new Store(maxTextBytes)).ParamName
        );

    // A database package's store, as far as its constructor goes.
    private sealed class Store(int maxTextBytes) : CommandReceiptStore("receipts", maxTextBytes)
    {
        public override string CreateTableSql() => throw new NotSupportedException();

        protected override Task LockAsync(
            DbTransaction transaction,
            CommandReceiptKey key,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }
}
