using System.Data.Common;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Gloaming.Tenancy.Postgres.Tests;

public sealed class ApplyCancellationTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("apply", "workspace.accounts")]
    // The verification reads only the catalog, so it waits for a catalog's own table: the read of
    // a relation for pg_inherits, and the read of its policies for pg_policy.
    [InlineData("verify", "pg_catalog.pg_inherits")]
    [InlineData("verify", "pg_catalog.pg_policy")]
    public async Task Policies_CancelledWhileAStatementWaits_ThrowOperationCanceled(
        string operation,
        string table
    )
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.First(proof.Admin);
        await TenantRls.ApplyAsync(deployment, Token);
        await using var holder = new NpgsqlConnection(proof.Admin);
        await holder.OpenAsync(Token);
        await using var holding = await holder.BeginTransactionAsync(Token);
        await using (
            var hold = new NpgsqlCommand($"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE", holder)
        )
            await hold.ExecuteNonQueryAsync(Token);

        await using var runtime = new NpgsqlConnection(proof.Runtime);
        await runtime.OpenAsync(Token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        Task waiting =
            operation == "apply"
                ? TenantRls.ApplyAsync(deployment, caller.Token)
                : TenantRls.VerifyAsync(deployment, runtime, caller.Token);
        await PostgreSqlSessions.WaitForBlockedAsync(proof.Admin, cancellationToken: Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(waiting, caller)
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        // The connection is the caller's, and still serves it.
        await holding.RollbackAsync(Token);
        Assert.Equal(4, (await TenantRls.VerifyAsync(deployment, runtime, Token)).Count);
    }

    // The consumer's interceptors run inside the begin of the transaction.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Policies_WhoseBeginReportsTheCancellationItsOwnWay_ThrowTheCallersCancellation(
        bool statement
    )
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Exception failure = statement
            ? new CancelledStatement()
            : new OperationCanceledException(new CancellationToken(canceled: true));
        await using var deployment = DeploymentDatabase.First(
            proof.Admin,
            new FailingBegin(caller, failure)
        );

        var thrown = await Record.ExceptionAsync(() =>
            TenantRls.ApplyAsync(deployment, caller.Token)
        );

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    private sealed class CancelledStatement() : DbException("Operation cancelled by user.");

    private sealed class FailingBegin(CancellationTokenSource caller, Exception failure)
        : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default
        )
        {
            await caller.CancelAsync();
            throw failure;
        }
    }
}
