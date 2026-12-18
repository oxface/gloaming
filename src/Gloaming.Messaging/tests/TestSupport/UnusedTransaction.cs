using System.Data;
using System.Data.Common;

namespace Gloaming.Messaging.TestSupport;

/// <summary>A transaction no store may use: every member throws. A store that refuses its input
/// before touching the transaction never notices.</summary>
public sealed class UnusedTransaction : DbTransaction
{
    public override IsolationLevel IsolationLevel => throw Used();

    protected override DbConnection DbConnection => throw Used();

    public override void Commit() => throw Used();

    public override void Rollback() => throw Used();

    private static InvalidOperationException Used() =>
        new("The store used the transaction before refusing its input.");
}
