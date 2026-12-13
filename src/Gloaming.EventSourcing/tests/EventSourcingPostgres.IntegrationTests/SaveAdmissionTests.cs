using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.Postgres.IntegrationTests.RebuildConsumer;

namespace Gloaming.EventSourcing.Postgres.IntegrationTests;

// Event rows can reach a save without AppendAsync admitting their payloads: staged directly
// through EF, or replaced on the tracked row after the append. The save guard admits them.
public sealed class SaveAdmissionTests(PostgreSqlFixture postgres)
    : IClassFixture<PostgreSqlFixture>
{
    private const int PayloadBudget = 1_048_576;

    private static readonly DateTimeOffset Later = new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, string, string> Writes()
    {
        var writes = new TheoryData<string, string, string>();
        foreach (string write in new[] { "staged", "replaced" })
        foreach (
            string payload in new[] { "deepest", "deep", "long", "repeated", "distinct", "null" }
        )
        foreach (string save in new[] { "sync", "async", "capability" })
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
        var (connection, id) = await SeedAsync(postgres);
        using var document = JsonDocument.Parse(
            payload switch
            {
                // The feed's whole-row capture can unwrap 64 nested payload containers.
                "deepest" => new string('[', 64) + "1" + new string(']', 64),
                "deep" => new string('[', 65) + "1" + new string(']', 65),
                // One canonical byte over the budget.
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
        await using var services = Services(connection, save == "capability");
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
            await AssertCommittedAsync(connection, id, 20, 3);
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
        await AssertCommittedAsync(connection, id);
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

    private static ServiceProvider Services(string connection, bool useCoordinator)
    {
        var services = new ServiceCollection();
        if (useCoordinator)
            services.AddEventStreamValidation<LedgerDatabase>();
        services.AddDbContext<LedgerDatabase>(
            (dependencies, options) =>
            {
                options.UseNpgsql(connection);
                if (useCoordinator)
                    options.ConfigureGloamingCapabilities<LedgerDatabase>(dependencies);
            }
        );
        services.AddScoped(dependencies => new LedgerDatabase(
            dependencies.GetRequiredService<DbContextOptions<LedgerDatabase>>(),
            useCoordinator
        ));
        return services.BuildServiceProvider();
    }
}
