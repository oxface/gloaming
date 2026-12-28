using System.Data.Common;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Gloaming.Tenancy.Postgres.Tests;

// The statements held here read no table of the consumer: the settings statement of a verification,
// the login reads of the two verifications and the two tenant setups. Each looks a type or an
// operator up in the catalog, so a lock on that catalog keeps it waiting on a backend that has not
// read the catalog yet.
public sealed class SetupCancellationTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("verify settings")]
    [InlineData("verify policies")]
    [InlineData("verify lane")]
    [InlineData("set up connection")]
    [InlineData("set up transaction")]
    public async Task Statement_CancelledWhileItWaitsForTheCatalog_ThrowsOperationCanceled(
        string operation
    )
    {
        await using var proof = await ProofDatabase.CreateAsync(postgres, Token);
        // Npgsql reads the types on a data source's first connection; that happens before the lock,
        // and the pool then starts a new backend.
        await using (var first = new NpgsqlConnection(proof.Runtime))
        {
            await first.OpenAsync(Token);
            NpgsqlConnection.ClearPool(first);
        }

        // The settings statement comes first and names a type; the others look an operator up.
        string catalog =
            operation == "verify settings" ? "pg_catalog.pg_type" : "pg_catalog.pg_operator";
        await using var holder = new NpgsqlConnection(proof.Admin);
        await holder.OpenAsync(Token);
        await using var holding = await holder.BeginTransactionAsync(Token);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var context = new Operation(
            proof.Runtime,
            ProofDatabase.Alpha,
            configure: options => options.AddInterceptors(new HoldOnceOpen(HoldAsync)),
            scope: operation == "set up connection"
                ? RlsScope.TransactionOrConnection
                : RlsScope.Transaction
        );
        var database = context.Database;
        await using var lane = new NpgsqlConnection(proof.Runtime);
        if (operation.StartsWith("verify", StringComparison.Ordinal))
        {
            await lane.OpenAsync(Token);
            await HoldAsync();
        }
        else if (operation == "set up transaction")
            await database.Database.OpenConnectionAsync(Token);

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task waiting = operation switch
        {
            "verify settings" or "verify policies" => TenantRls.VerifyAsync(
                database,
                lane,
                caller.Token
            ),
            "verify lane" => TenantRls.VerifyLaneAsync(lane, "lane", caller.Token),
            "set up connection" => database.Database.OpenConnectionAsync(caller.Token),
            _ => database.Database.BeginTransactionAsync(caller.Token),
        };
        await Task.WhenAny(held.Task, waiting);
        await PostgreSqlSessions.WaitForWaiterAsync(holding, catalog, waiting, Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelledWait.CancelAsync(waiting, caller)
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);

        async Task HoldAsync()
        {
            await using var hold = new NpgsqlCommand(
                $"LOCK TABLE {catalog} IN ACCESS EXCLUSIVE MODE",
                holder,
                holding
            );
            await hold.ExecuteNonQueryAsync(Token);
            held.SetResult();
        }
    }

    // EF opens the connection itself, and the package sets it up at once. This interceptor runs
    // between the two, so the lock is taken on an open connection and only the setup waits for it.
    private sealed class HoldOnceOpen(Func<Task> holdAsync) : DbConnectionInterceptor
    {
        public override Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) => holdAsync();
    }
}
