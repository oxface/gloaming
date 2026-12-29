using System.Data;
using System.Data.Common;
using System.Transactions;
using Gloaming.AdoNet.StorageAuthoring;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.AdoNet.Tests;

public sealed class DriverTransactionTests
{
    private const string Operation = "Counting apples";

    private static readonly Action<DbTransaction> Open = transaction =>
        DriverTransaction.RequireOpen(transaction, Operation);
    private static readonly Action<DbTransaction> ReadCommitted = transaction =>
        DriverTransaction.RequireReadCommitted(transaction, Operation);

    public static TheoryData<bool> BothChecks => new(true, false);

    [Theory]
    [MemberData(nameof(BothChecks))]
    public void OpenTransaction_AtReadCommitted_IsAccepted(bool readCommitted)
    {
        using var connection = new FakeConnection();
        using var transaction = new FakeTransaction(connection, IsolationLevel.ReadCommitted);

        Check(readCommitted)(transaction);
    }

    [Fact]
    public void IsolationLevel_OtherThanReadCommitted_IsRefusedOnlyWhereItIsRequired()
    {
        using var connection = new FakeConnection();
        using var transaction = new FakeTransaction(connection, IsolationLevel.Serializable);

        Open(transaction);

        AssertRefused(ReadCommitted, transaction);
    }

    // Its isolation level throws another exception, so the refusal also shows that it was not read.
    [Theory]
    [MemberData(nameof(BothChecks))]
    public void EndedTransaction_BeforeItsIsolationLevelIsRead_IsRefused(bool readCommitted)
    {
        using var transaction = new FakeTransaction(null, IsolationLevel.ReadCommitted);

        AssertRefused(Check(readCommitted), transaction);
    }

    [Theory]
    [MemberData(nameof(BothChecks))]
    public void OpenTransaction_BesideAnAmbientOne_IsRefused(bool readCommitted)
    {
        using var connection = new FakeConnection();
        using var transaction = new FakeTransaction(connection, IsolationLevel.ReadCommitted);
        using var ambient = new TransactionScope();

        AssertRefused(Check(readCommitted), transaction);
    }

    [Theory]
    [MemberData(nameof(BothChecks))]
    public void Transaction_ThatIsNull_IsRefusedAsAnArgument(bool readCommitted) =>
        Assert.Throws<ArgumentNullException>("transaction", () => Check(readCommitted)(null!));

    private static Action<DbTransaction> Check(bool readCommitted) =>
        readCommitted ? ReadCommitted : Open;

    private static void AssertRefused(Action<DbTransaction> check, DbTransaction transaction)
    {
        var refusal = Assert.Throws<InvalidOperationException>(() => check(transaction));

        Assert.Contains(Operation, refusal.Message, StringComparison.Ordinal);
    }
}
