using System.Data;
using System.Data.Common;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.Tenancy.Postgres.Tests;

// What a caller who cancelled receives when a statement of the package's own ends with another
// error than PostgreSQL's report of the cancellation.
public sealed class StatementCancellationTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The trigger waits for a lock as a policy is created, and answers the cancel with an error of
    // its own. The verification creates its probe policies.
    [Theory]
    [InlineData("apply")]
    [InlineData("verify")]
    public async Task Policies_WhoseTriggerAnswersTheCancelWithAnError_ThrowTheCallersCancellation(
        string operation
    )
    {
        await using var proof = await DeploymentDatabase.CreateProofAsync(postgres, Token);
        await using var deployment = DeploymentDatabase.First(proof.Admin);
        await TenantRls.ApplyAsync(deployment, Token);
        await proof.AdminSqlAsync(
            """
            CREATE FUNCTION workspace.answer_the_cancel() RETURNS event_trigger
            LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_catalog.pg_advisory_xact_lock(1);
            EXCEPTION WHEN query_canceled THEN
                RAISE unique_violation;
            END $$;
            CREATE EVENT TRIGGER answer_the_cancel ON ddl_command_start
                WHEN TAG IN ('CREATE POLICY') EXECUTE FUNCTION workspace.answer_the_cancel();
            """,
            Token
        );
        await using var holder = new NpgsqlConnection(proof.Admin);
        await holder.OpenAsync(Token);
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(1)", holder))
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

        var cancelled = Assert.IsType<OperationCanceledException>(
            await Record.ExceptionAsync(() => waiting)
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Equal(
            PostgresErrorCodes.UniqueViolation,
            Assert.IsType<PostgresException>(cancelled.InnerException).SqlState
        );
    }

    [Theory]
    [InlineData("verify")]
    [InlineData("verify lane")]
    [InlineData("begin")]
    [InlineData("open")]
    [InlineData("adopt")]
    public async Task Statement_LosingItsConnectionAsTheCallerCancels_ThrowsTheCallersCancellation(
        string operation
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var thrown = await LoseConnectionAsync(operation, caller.Cancel, caller.Token);

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.IsAssignableFrom<NpgsqlException>(cancelled.InnerException);
    }

    [Theory]
    [InlineData("verify")]
    [InlineData("verify lane")]
    [InlineData("begin")]
    [InlineData("open")]
    [InlineData("adopt")]
    public async Task Statement_LosingItsConnectionWithoutCancellation_ThrowsTheDriversException(
        string operation
    )
    {
        var thrown = await LoseConnectionAsync(operation, () => { }, Token);

        Assert.IsAssignableFrom<NpgsqlException>(thrown);
    }

    // The backend is gone before the statement is sent, so the driver notices while it runs and
    // reports the lost connection first.
    private async Task<Exception?> LoseConnectionAsync(
        string operation,
        Action lost,
        CancellationToken caller
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        if (operation == "open")
        {
            var ending = new EndingSession(connection => EndAsync(proof, connection, lost));
            await using var session = new Operation(
                proof.Runtime,
                ProofDatabase.Alpha,
                configure: options => options.AddInterceptors(ending),
                scope: RlsScope.TransactionOrConnection
            );
            return await Record.ExceptionAsync(() =>
                session.Database.Database.OpenConnectionAsync(caller)
            );
        }

        if (operation.StartsWith("verify", StringComparison.Ordinal))
        {
            await using var model = DeploymentDatabase.First(proof.Runtime);
            await using var runtime = new NpgsqlConnection(proof.Runtime);
            await runtime.OpenAsync(Token);
            await EndAsync(proof, runtime, lost);
            return await Record.ExceptionAsync(() =>
                operation == "verify"
                    ? TenantRls.VerifyAsync(model, runtime, caller)
                    : TenantRls.VerifyLaneAsync(runtime, "exempt_lane", caller)
            );
        }

        await using var owning = new AdoptionOperation(proof, ProofDatabase.Alpha);
        var notes = owning.Notes.Database;
        await notes.OpenConnectionAsync(Token);
        var connection = (NpgsqlConnection)notes.GetDbConnection();
        if (operation == "begin")
        {
            await EndAsync(proof, connection, lost);
            return await Record.ExceptionAsync(() => notes.BeginTransactionAsync(caller));
        }

        await using var transaction = await notes.BeginTransactionAsync(Token);
        await using var journal = owning.Adopting<JournalDatabase>(connection);
        await EndAsync(proof, connection, lost);
        return await Record.ExceptionAsync(() =>
            journal.Database.UseTransactionAsync(transaction.GetDbTransaction(), caller)
        );
    }

    private static async Task EndAsync(
        ProofDatabase proof,
        NpgsqlConnection connection,
        Action lost
    )
    {
        Assert.True(
            await proof.AdminScalarAsync<bool>(
                $"SELECT pg_terminate_backend({connection.ProcessID}, 10000)",
                Token
            )
        );
        connection.StateChange += (_, change) =>
        {
            if (change.CurrentState != ConnectionState.Open)
                lost();
        };
    }

    // Runs before the package's own interceptor.
    private sealed class EndingSession(Func<NpgsqlConnection, Task> ending)
        : DbConnectionInterceptor
    {
        public override Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) => ending((NpgsqlConnection)connection);
    }
}
