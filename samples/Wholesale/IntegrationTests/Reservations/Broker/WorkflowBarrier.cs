using Gloaming.Samples.Wholesale.Worker.Broker;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Disposable-database trigger: observe a writer inside its native transaction before
// allowing it to commit. This supplies deterministic races and hold points.
internal sealed class WorkflowBarrier(NpgsqlConnection owner, string database) : IAsyncDisposable
{
    private const int LockKey = 182914;

    internal static async Task<WorkflowBarrier> HoldAsync(
        string database,
        bool insert,
        string table,
        CancellationToken token
    )
    {
        var owner = new NpgsqlConnection(database);
        await owner.OpenAsync(token);
        try
        {
            await using var command = new NpgsqlCommand(
                $"""
                SELECT pg_advisory_lock({LockKey});
                CREATE FUNCTION public.workflow_proof_barrier() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM pg_advisory_xact_lock({LockKey});
                    RETURN NEW;
                END;
                $$;
                """
                    + $"CREATE TRIGGER workflow_proof_barrier BEFORE {(insert ? "INSERT" : "UPDATE")} ON {table} FOR EACH ROW "
                    + "EXECUTE FUNCTION public.workflow_proof_barrier();",
                owner
            );
            await command.ExecuteNonQueryAsync(token);
            return new(owner, database);
        }
        catch
        {
            await owner.DisposeAsync();
            throw;
        }
    }

    internal Task WaitForAdvisoryAsync(int count, CancellationToken token) =>
        Wait.UntilBlockedAsync(database, count, token, "advisory");

    internal Task WaitForRowWriterAsync(CancellationToken token) =>
        Wait.UntilBlockedAsync(database, 1, token, "transactionid");

    internal async Task ReleaseAsync(CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"SELECT pg_advisory_unlock({LockKey})", owner);
        await command.ExecuteNonQueryAsync(token);
    }

    public async ValueTask DisposeAsync() => await owner.DisposeAsync();
}
