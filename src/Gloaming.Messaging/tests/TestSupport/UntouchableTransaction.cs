using System.Data;
using System.Data.Common;

namespace Gloaming.Messaging.TestSupport;

// A transaction no storage call may touch, for proofs that arguments are rejected first.
public sealed class UntouchableTransaction : DbTransaction
{
    public override IsolationLevel IsolationLevel => throw Touched();

    protected override DbConnection DbConnection => throw Touched();

    public override void Commit() => throw Touched();

    public override void Rollback() => throw Touched();

    private static InvalidOperationException Touched() =>
        new("The operation touched the transaction before rejecting its arguments.");
}
