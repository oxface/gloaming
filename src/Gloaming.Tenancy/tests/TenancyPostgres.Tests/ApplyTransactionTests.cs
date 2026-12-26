using System.Data.Common;
using System.Transactions;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.Tenancy.Postgres.Tests;

// The transaction that ApplyAsync begins and commits itself, the caller's ended one, and an ambient
// one beside the caller's.
public sealed class ApplyTransactionTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OwnedCommit_WhenTheCallerCancelsAsItBegins_StillCommits()
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using var deployment = DeploymentDatabase.First(
            proof.Admin,
            new CommitFault { Before = cancellation.CancelAsync }
        );

        await TenantRls.ApplyAsync(deployment, cancellation.Token);

        Assert.Equal(DeploymentDatabase.Protected, await ApplyTests.CatalogAsync(proof));
    }

    // Either the acknowledgment is lost after the server committed, or the session ends before the
    // commit reaches it. The caller can't tell which, and runs the deployment again on the same
    // context.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task OwnedCommit_WhenUnconfirmed_IsReportedOnceAndARepeatLeavesTheSamePolicies(
        bool committed,
        bool retryingStrategy
    )
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        // An I/O failure is transient to Npgsql, so a retrying strategy would repeat it.
        var lost = new NpgsqlException("Acknowledgment lost.", new IOException());
        var fault = committed
            ? new CommitFault { After = () => throw lost }
            : new CommitFault
            {
                Before = () =>
                    proof.AdminSqlAsync(
                        """
                        SELECT pg_terminate_backend(pid) FROM pg_stat_activity
                        WHERE datname = current_database() AND pid <> pg_backend_pid()
                        """,
                        Token
                    ),
            };
        await using var deployment = DeploymentDatabase.First(proof.Admin, fault, retryingStrategy);

        var uncertain = await Assert.ThrowsAsync<TenantRlsCommitNotConfirmedException>(() =>
            TenantRls.ApplyAsync(deployment, Token)
        );

        Assert.Equal(deployment.GetType(), uncertain.ContextType);
        Assert.IsAssignableFrom<NpgsqlException>(uncertain.InnerException);
        Assert.Equal(1, fault.Commits);
        Assert.Equal(
            committed ? DeploymentDatabase.Protected : DeploymentDatabase.Unprotected,
            await ApplyTests.CatalogAsync(proof)
        );

        fault.Before = fault.After = null;
        await TenantRls.ApplyAsync(deployment, Token);

        Assert.Equal(DeploymentDatabase.Protected, await ApplyTests.CatalogAsync(proof));
    }

    // The connection closes as the transaction is disposed. That failure is transient too, so a
    // retrying strategy would repeat the deployment if it replaced the commit's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedCommit_WhenUnconfirmedAndTheCleanupFails_IsStillReportedOnce(
        bool retryingStrategy
    )
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        var lost = new NpgsqlException("Acknowledgment lost.", new IOException());
        var cleanups = 0;
        var fault = new CommitFault { After = () => throw lost };
        fault.Closing = () =>
        {
            cleanups++;
            throw new NpgsqlException("Cleanup failed.", new IOException());
        };
        await using var deployment = DeploymentDatabase.First(proof.Admin, fault, retryingStrategy);

        var uncertain = await Assert.ThrowsAsync<TenantRlsCommitNotConfirmedException>(() =>
            TenantRls.ApplyAsync(deployment, Token)
        );

        fault.After = fault.Closing = null;
        Assert.Same(lost, uncertain.InnerException);
        Assert.Equal(1, cleanups);
        Assert.Equal(1, fault.Commits);
        Assert.Equal(DeploymentDatabase.Protected, await ApplyTests.CatalogAsync(proof));
    }

    // The caller's transaction isn't part of the ambient one, so its policies would stay after the
    // ambient one rolled back.
    [Fact]
    public async Task PolicyDeployment_BesideAnAmbientTransactionThatRollsBack_IsRejectedWithoutChanges()
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.First(proof.Admin);
        await using var transaction = await deployment.Database.BeginTransactionAsync(Token);
        Exception? refusal;
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            refusal = await Record.ExceptionAsync(() => TenantRls.ApplyAsync(deployment, Token));

        await transaction.CommitAsync(Token);

        Assert.Equal(DeploymentDatabase.Unprotected, await ApplyTests.CatalogAsync(proof));
        Assert.IsType<InvalidOperationException>(refusal);
    }

    // EF keeps its transaction object when the native one ends underneath it.
    [Theory]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("dispose")]
    public async Task PolicyDeployment_OnAnEndedTransaction_IsRefusedByNameWithoutChanges(
        string end
    )
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.First(proof.Admin);
        await using var transaction = await deployment.Database.BeginTransactionAsync(Token);
        var native = transaction.GetDbTransaction();
        await (
            end switch
            {
                "commit" => native.CommitAsync(Token),
                "rollback" => native.RollbackAsync(Token),
                _ => native.DisposeAsync().AsTask(),
            }
        );

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRls.ApplyAsync(deployment, Token)
        );

        Assert.Contains("Applying tenant row security", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(DeploymentDatabase.Unprotected, await ApplyTests.CatalogAsync(proof));
    }

    // Runs a step just before EF sends a commit, after the server has acknowledged it, or as EF
    // closes the connection.
    private sealed class CommitFault : DbTransactionInterceptor, IDbConnectionInterceptor
    {
        public Func<Task>? Before { get; set; }

        public Func<Task>? After { get; set; }

        public Func<Task>? Closing { get; set; }

        public int Commits { get; private set; }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            Commits++;
            if (Before is not null)
                await Before();

            return result;
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) => After?.Invoke() ?? Task.CompletedTask;

        public async ValueTask<InterceptionResult> ConnectionClosingAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result
        )
        {
            if (Closing is not null)
                await Closing();

            return result;
        }
    }
}
