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
    [InlineData("apply")]
    [InlineData("verify")]
    public async Task Policies_CancelledWhileAStatementWaits_ThrowOperationCanceled(
        string operation
    )
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.First(proof.Admin);
        await TenantRls.ApplyAsync(deployment, Token);
        await using var holder = new NpgsqlConnection(proof.Admin);
        await holder.OpenAsync(Token);
        await using var holding = await holder.BeginTransactionAsync(Token);
        // The verification reads only the catalog, so it waits for the catalog's table.
        string table = operation == "apply" ? "workspace.accounts" : "pg_catalog.pg_policy";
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
        await caller.CancelAsync();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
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
