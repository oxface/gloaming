using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.TestSupport.RebuildConsumer;

namespace Gloaming.EventSourcing.TestSupport;

// Event rows can reach a save without AppendAsync admitting their payloads: staged directly
// through EF, or replaced on the tracked row after the append. The save guard admits them.
public abstract class SaveAdmissionTests(TestDatabase provider)
{
    private const int PayloadBudget = 1_048_576;
    private const int ConfiguredBudget = 64;

    private static readonly DateTimeOffset Later = new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, string, string> Writes()
    {
        var writes = new TheoryData<string, string, string>();
        foreach (string write in new[] { "staged", "replaced" })
        foreach (
            string payload in new[] { "deepest", "deep", "long", "repeated", "distinct", "null" }
        )
        foreach (string save in new[] { "sync", "async" })
            writes.Add(write, payload, save);

        // A saved row is append-only, so replacing its payload fails before admission.
        writes.Add("stored", "deepest", "async");
        writes.Add("stored", "long", "async");
        return writes;
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task InsertedEventPayloadsMeetAppendAdmissionBeforeCommit(
        string write,
        string payload,
        string save
    )
    {
        var (connection, id) = await SeedAsync(provider);
        using var document = JsonDocument.Parse(
            payload switch
            {
                // The feed's whole-row capture can unwrap 64 nested payload containers.
                "deepest" => new string('[', 64) + "1" + new string(']', 64),
                "deep" => new string('[', 65) + "1" + new string(']', 65),
                // One byte of JSON text over the budget.
                "long" => $"[\"{new string('x', PayloadBudget - 3)}\"]",
                // A name repeated after unescaping, of which JSONB would keep only the last.
                "repeated" => """{"x":1,"\u0078":2}""",
                // Names differing only in case, or repeated only across objects, stay distinct.
                "distinct" => """{"a":1,"A":2,"o":[{"x":1},{"x":2}]}""",
                _ => "null",
            },
            // The consumer's own parser accepts the value; admission still applies the bound.
            new JsonDocumentOptions { MaxDepth = 128 }
        );
        await using var services = Services(connection);
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<LedgerDatabase>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        if (write == "staged")
            await StageAsync(database, id, document.RootElement);
        else if (write == "replaced")
        {
            var store = new LedgerStore(database);
            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            ledger.Move(5);
            await store.AppendAsync(ledger, Token);
            database
                .ChangeTracker.Entries<StoredEventRecord>()
                .Single(entry => entry.State == EntityState.Added)
                .Entity.Payload = document.RootElement;
        }
        else
            (await database.Set<StoredEventRecord>().FirstAsync(Token)).Payload =
                document.RootElement;

        Func<Task> saving =
            save == "sync"
                ? () => Task.FromResult(database.SaveChanges())
                : () => database.SaveChangesAsync(Token);
        if (write != "stored" && payload is "deepest" or "distinct")
        {
            await saving();
            await transaction.CommitAsync(Token);
            await AssertCommittedAsync(provider, connection, id, 20, 3);
            return;
        }

        if (write == "stored" || payload == "null")
            await Assert.ThrowsAsync<InvalidOperationException>(saving);
        else
        {
            var failure = await Assert.ThrowsAnyAsync<JsonException>(saving);
            if (payload == "repeated")
                Assert.Equal(
                    "The event payload repeats a property name within one object, and PostgreSQL JSONB keeps only the last one.",
                    failure.Message
                );
        }
        // Nothing reached the transaction, so even committing it leaves the stream unchanged.
        await transaction.CommitAsync(Token);
        await AssertCommittedAsync(provider, connection, id);
    }

    // An events table configured with its own budget passes it to the save guard: a staged
    // payload of exactly the budget commits, and one byte more is refused before anything
    // reaches the transaction.
    [Theory]
    [InlineData(ConfiguredBudget, true)]
    [InlineData(ConfiguredBudget + 1, false)]
    public async Task TheSaveGuardAppliesTheEventsTablesConfiguredBudget(int bytes, bool admitted)
    {
        var (connection, id) = await SeedAsync(provider);
        using var document = JsonDocument.Parse($"[\"{new string('x', bytes - 4)}\"]");
        var services = new ServiceCollection();
        services.AddEventStreamValidation<BudgetedLedgerDatabase>();
        services.AddDbContext<BudgetedLedgerDatabase>(
            (dependencies, options) =>
                options
                    .UseLedger(provider, connection)
                    .ConfigureGloamingCapabilities<BudgetedLedgerDatabase>(dependencies)
        );
        await using var built = services.BuildServiceProvider();
        await using var scope = built.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<BudgetedLedgerDatabase>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await StageAsync(database, id, document.RootElement);

        if (admitted)
        {
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
            await AssertCommittedAsync(provider, connection, id, 20, 3);
            return;
        }

        var failure = await Assert.ThrowsAsync<JsonException>(() =>
            database.SaveChangesAsync(Token)
        );
        Assert.Equal(
            $"The event payload exceeds {ConfiguredBudget} bytes of JSON text.",
            failure.Message
        );
        await transaction.CommitAsync(Token);
        await AssertCommittedAsync(provider, connection, id);
    }

    // Advances the stream exactly as an append would, without AppendAsync.
    private static async Task StageAsync(LedgerDatabase database, Guid id, JsonElement payload)
    {
        var header = await database.Set<LedgerStream>().SingleAsync(row => row.Id == id, Token);
        var state = await database.Set<BalanceRow>().SingleAsync(row => row.LedgerId == id, Token);
        header.Version = 3;
        header.UpdatedAt = Later;
        header.ConcurrencyStamp = Guid.NewGuid();
        state.Version = 3;
        state.RecordedAt = Later;
        state.State = JsonSerializer.SerializeToElement(new Balance(20));
        database.Add(
            new StoredEventRecord
            {
                EventId = Guid.NewGuid(),
                StreamId = id,
                StreamVersion = 3,
                EventName = "movement",
                SchemaVersion = 1,
                RecordedAt = Later,
                Payload = payload,
            }
        );
    }

    private ServiceProvider Services(string connection)
    {
        var services = new ServiceCollection();
        services.AddEventStreamValidation<LedgerDatabase>();
        services.AddDbContext<LedgerDatabase>(
            (dependencies, options) =>
                options
                    .UseLedger(provider, connection)
                    .ConfigureGloamingCapabilities<LedgerDatabase>(dependencies)
        );
        return services.BuildServiceProvider();
    }

    // The ledger tables with a small events-table budget.
    private sealed class BudgetedLedgerDatabase(DbContextOptions<BudgetedLedgerDatabase> options)
        : LedgerDatabase(options)
    {
        protected override int MaximumPayloadBytes => ConfiguredBudget;
    }
}
