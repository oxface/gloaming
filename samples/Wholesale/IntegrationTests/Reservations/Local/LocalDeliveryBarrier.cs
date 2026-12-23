using Gloaming.Samples.Wholesale.Worker.Local;
using Npgsql;
using static Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Local.ProcessRecoveryTests;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Local;

// Disposable-database triggers expose real transaction cuts without production fault switches.
internal sealed class LocalDeliveryBarrier(NpgsqlConnection owner, string database)
    : IAsyncDisposable
{
    private const int LockKey = 231015;

    internal static async Task<LocalDeliveryBarrier> HoldAsync(
        LocalWorkflowProof proof,
        CrashCut cut,
        CancellationToken token
    )
    {
        bool beforeIntake = cut == CrashCut.BeforeInventoryIntakeCommit;
        bool reply = cut == CrashCut.AfterSalesReplyIntakeBeforeReplyAcknowledgment;
        string database = beforeIntake || reply ? proof.Inventory : proof.Sales;
        string target = beforeIntake
            ? "AFTER INSERT ON inventory.inbox_messages"
            : $"BEFORE UPDATE ON {(reply ? "inventory" : "sales")}.outbox_messages";
        string condition = beforeIntake ? "" : "WHEN (NEW.dispatched_at IS NOT NULL)";
        var owner = new NpgsqlConnection(database);
        await owner.OpenAsync(token);
        try
        {
            await using var command = new NpgsqlCommand(
                $"""
                SELECT pg_advisory_lock({LockKey});
                CREATE FUNCTION public.local_delivery_barrier() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM pg_advisory_xact_lock({LockKey});
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER local_delivery_barrier {target} FOR EACH ROW {condition}
                EXECUTE FUNCTION public.local_delivery_barrier();
                """,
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

    internal Task WaitForBlockedAsync(CancellationToken token) =>
        Wait.UntilBlockedAsync(database, 1, token, "advisory");

    // After the release, the killed process's session ends once PostgreSQL notices the lost client.
    internal Task WaitForNoneBlockedAsync(CancellationToken token) =>
        Wait.EventuallyAsync(
            async waiting => await Wait.BlockedSessionsAsync(database, waiting, "advisory") == 0,
            TimeSpan.FromSeconds(30),
            token
        );

    internal async Task ReleaseAsync(CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"SELECT pg_advisory_unlock({LockKey})", owner);
        await command.ExecuteNonQueryAsync(token);
    }

    public ValueTask DisposeAsync() => owner.DisposeAsync();
}
