using System.Data.Common;
using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Messaging.DueIntentsPostgres.IntegrationTests;

public sealed class DueIntentContractTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Due = new(2026, 11, 4, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false, "accept")]
    [InlineData(true, "accept")]
    [InlineData(false, "detach")]
    [InlineData(true, "detach")]
    [InlineData(false, "clear")]
    [InlineData(true, "clear")]
    public async Task UnsavedOccurrenceCannotDisappearFromItsBusinessSave(
        bool asynchronous,
        string suppression
    )
    {
        string connection = await SetupAsync();
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            new PostgresDueIntents<ContractDatabase>(database, Outbox).Stage(Key(), Due, Message());
            database.Add(new Effect { Id = 1 });
            if (suppression == "accept")
                database.ChangeTracker.AcceptAllChanges();
            else if (suppression == "detach")
                database.ChangeTracker.Entries<DueIntentRecord>().Single().State =
                    EntityState.Detached;
            else
                database.ChangeTracker.Clear();

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SaveAsync(database, asynchronous)
            );
            await transaction.RollbackAsync(Token);
        }

        await ExpectedAsync(connection, 0, 0, 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheReleasedOccurrenceMustSurviveTheSameSave(bool asynchronous)
    {
        string connection = await SetupAsync();
        await SeedAsync(connection);
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Single(
                await new PostgresDueIntents<ContractDatabase>(database, Outbox).ReleaseAsync(
                    "global",
                    Due,
                    1,
                    Token
                )
            );
            database.Add(new Effect { Id = 1 });
            database.ChangeTracker.Entries<DueIntentRecord>().Single().State =
                EntityState.Unchanged;

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SaveAsync(database, asynchronous)
            );
            await transaction.RollbackAsync(Token);
        }

        await ExpectedAsync(connection, 1, 0, 0);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task GenuineStoredHandoffSupportsRepeatedSavesAndExplicitNativeAcceptance(
        bool asynchronous,
        bool acceptOnSuccess
    )
    {
        string connection = await SetupAsync();
        await SeedAsync(connection);
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await new PostgresDueIntents<ContractDatabase>(database, Outbox).ReleaseAsync(
                "global",
                Due,
                1,
                Token
            );
            Assert.Equal(1, await SaveAsync(database, asynchronous, acceptOnSuccess));
            if (!acceptOnSuccess)
                database.ChangeTracker.AcceptAllChanges();

            Assert.Equal(0, database.SaveChanges());
            Assert.Equal(0, await database.SaveChangesAsync(Token));
            await transaction.CommitAsync(Token);
        }

        await ExpectedAsync(connection, 1, 1, 0, DueIntentState.Released);
        await using var read = Open(connection);
        var outgoing = await read.Set<OutboxRow>().SingleAsync(Token);
        Assert.Null(outgoing.TenantKey);
        Assert.Equal("global-route", outgoing.RouteKey);
        Assert.Equal("reminder.ready", outgoing.MessageName);
        Assert.Equal(7, outgoing.SchemaVersion);
        Assert.Equal("conversation", outgoing.CorrelationId);
        Assert.Equal("cause", outgoing.CausationId);
        Assert.Equal(
            "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
            outgoing.TraceParent
        );
        Assert.Equal("vendor=value", outgoing.TraceState);
        Assert.True(
            JsonElement.DeepEquals(
                JsonSerializer.SerializeToElement(new { literal = 43 }),
                outgoing.Payload
            )
        );
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task StoredVerificationRejectsAnUndoneSavepoint(bool asynchronous, bool release)
    {
        string connection = await SetupAsync();
        await SeedAsync(connection);
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await transaction.CreateSavepointAsync("before", Token);
            var intents = new PostgresDueIntents<ContractDatabase>(database, Outbox);
            if (release)
                await intents.ReleaseAsync("global", Due, 1, Token);
            else
                Assert.Equal(
                    DueIntentSuppression.Suppressed,
                    await intents.SuppressAsync(Key(), Token)
                );

            await database.SaveChangesAsync(Token);
            await transaction.RollbackToSavepointAsync("before", Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SaveAsync(database, asynchronous)
            );
            await transaction.RollbackAsync(Token);
        }

        await ExpectedAsync(connection, 1, 0, 0);
    }

    // PostgreSQL stores this payload as {"a": [1.50, 2], "z": 1}: other text, the same JSON.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task StoredPayloadIsComparedAsJson(bool asynchronous, bool changed)
    {
        string connection = await SetupAsync();
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        using var payload = JsonDocument.Parse("""{ "z": 1, "a": [1.50, 2] }""");
        new PostgresDueIntents<ContractDatabase>(database, Outbox).Stage(
            Key(),
            Due,
            new OutgoingMessage(
                Guid.NewGuid(),
                "global-route",
                "reminder.ready",
                7,
                payload.RootElement
            )
        );
        Assert.Equal(1, await SaveAsync(database, asynchronous));
        if (changed)
        {
            string tampered = """{"a": [1.50, 2], "z": 2}""";
            await database.Database.ExecuteSqlAsync(
                $"UPDATE timers.due_intents SET payload = CAST({tampered} AS jsonb)",
                Token
            );
        }

        if (changed)
            Assert.Equal(
                "An unchanged due-intent participant must already match stored values in the original transaction.",
                (
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        SaveAsync(database, asynchronous)
                    )
                ).Message
            );
        else
            Assert.Equal(0, await SaveAsync(database, asynchronous));

        await transaction.RollbackAsync(Token);
    }

    [Theory]
    [InlineData(nameof(DueIntentRecord.DueAt))]
    [InlineData(nameof(DueIntentRecord.Payload))]
    [InlineData(nameof(DueIntentRecord.MessageName))]
    [InlineData(nameof(DueIntentRecord.State))]
    public async Task StagedEnvelopeAndLifecycleCannotBeRewritten(string property)
    {
        string connection = await SetupAsync();
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        new PostgresDueIntents<ContractDatabase>(database, Outbox).Stage(Key(), Due, Message());
        var entry = database.ChangeTracker.Entries<DueIntentRecord>().Single();
        entry.Property(property).CurrentValue = property switch
        {
            nameof(DueIntentRecord.DueAt) => Due.AddDays(1),
            nameof(DueIntentRecord.Payload) => """{"literal":99}""",
            nameof(DueIntentRecord.MessageName) => "different-contract",
            _ => DueIntentState.Released,
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.SaveChangesAsync(Token));
    }

    // Staging bounds the payload by the UTF-8 bytes of its JSON text, 1 MiB by default, before
    // anything is tracked; a payload of exactly the budget is staged and saved.
    [Fact]
    public async Task StagingRefusesAPayloadBeyondTheBudgetBeforeTrackingIt()
    {
        string connection = await SetupAsync();
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        int budget = Gloaming.Json.JsonAdmission.DefaultMaximumBytes;

        var refused = Assert.Throws<JsonException>(() =>
            new PostgresDueIntents<ContractDatabase>(database, Outbox).Stage(
                Key(),
                Due,
                Sized(budget + 1)
            )
        );
        Assert.Equal("The message payload exceeds 1048576 bytes of JSON text.", refused.Message);
        Assert.Empty(database.ChangeTracker.Entries<DueIntentRecord>());

        await using var fresh = Open(connection);
        await using var staged = await fresh.Database.BeginTransactionAsync(Token);
        new PostgresDueIntents<ContractDatabase>(fresh, Outbox).Stage(Key(), Due, Sized(budget));
        await fresh.SaveChangesAsync(Token);
        await staged.CommitAsync(Token);
        await ExpectedAsync(connection, 1, 0, 0);

        static OutgoingMessage Sized(int bytes)
        {
            using var document = JsonDocument.Parse($"[\"{new string('x', bytes - 4)}\"]");
            return new(Guid.NewGuid(), "global-route", "reminder.ready", 7, document.RootElement);
        }
    }

    // PostgreSQL renders the stored payload with a space after every ',' and ':', which here
    // makes it about half as long again. Release enqueues it without that whitespace, so an
    // occurrence staged within the budget releases through an outbox with the same budget,
    // strings intact.
    [Fact]
    public async Task AnOccurrenceStagedJustWithinTheBudgetReleasesWithoutTheRenderedWhitespace()
    {
        string connection = await SetupAsync();
        int budget = Gloaming.Json.JsonAdmission.DefaultMaximumBytes;
        const string prefix = """{"note":"a, b: \"c d\" \\ e","items":[""";
        int remaining = budget - 1 - prefix.Length - "]}".Length;
        string first = remaining % 2 == 0 ? "10" : "0";
        string text =
            prefix
            + first
            + string.Concat(Enumerable.Repeat(",0", (remaining - first.Length) / 2))
            + "]}";
        Assert.Equal(1_048_575, System.Text.Encoding.UTF8.GetByteCount(text));
        using var staged = JsonDocument.Parse(text);
        Guid delivery = Guid.NewGuid();
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            new PostgresDueIntents<ContractDatabase>(database, Outbox).Stage(
                Key(),
                Due,
                new(delivery, "global-route", "reminder.ready", 7, staged.RootElement)
            );
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using (var owner = new NpgsqlConnection(connection))
        {
            await owner.OpenAsync(Token);
            await using var rendered = new NpgsqlCommand(
                "SELECT octet_length(payload::text) FROM timers.due_intents",
                owner
            );
            Assert.True((int)(await rendered.ExecuteScalarAsync(Token))! > budget);
        }

        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                [delivery],
                await new PostgresDueIntents<ContractDatabase>(database, Outbox).ReleaseAsync(
                    "global",
                    Due,
                    1,
                    Token
                )
            );
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await ExpectedAsync(connection, 1, 1, 0, DueIntentState.Released);
        await using var read = Open(connection);
        var outgoing = await read.Set<OutboxRow>().SingleAsync(Token);
        Assert.True(JsonElement.DeepEquals(staged.RootElement, outgoing.Payload));
        Assert.Equal("a, b: \"c d\" \\ e", outgoing.Payload.GetProperty("note").GetString());
    }

    [Fact]
    public async Task FailedOrReplacedOperationStateRequiresFreshRecovery()
    {
        string connection = await SetupAsync();
        await using var database = Open(connection);
        var intents = new PostgresDueIntents<ContractDatabase>(database, Outbox);
        await using (var first = await database.Database.BeginTransactionAsync(Token))
        {
            intents.Stage(Key(), Due, Message());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                intents.SuppressAsync(Key(), Token)
            );
            await first.RollbackAsync(Token);
        }

        await using var replacement = await database.Database.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.SaveChangesAsync(Token));
        await replacement.RollbackAsync(Token);
        await ExpectedAsync(connection, 0, 0, 0);
        await SeedAsync(connection);
        await ExpectedAsync(connection, 1, 0, 0);
    }

    [Fact]
    public async Task ReusedDeliveryIdentityFailsWithoutLosingPendingWork()
    {
        string connection = await SetupAsync();
        Guid delivery = Guid.NewGuid();
        await using (var old = Open(connection))
        {
            await using var transaction = await old.Database.BeginTransactionAsync(Token);
            await Outbox.EnqueueAsync(transaction.GetDbTransaction(), Message(delivery), Token);
            await transaction.CommitAsync(Token);
        }

        await SeedAsync(connection, delivery);
        await using (var release = Open(connection))
        {
            await using var transaction = await release.Database.BeginTransactionAsync(Token);
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                new PostgresDueIntents<ContractDatabase>(release, Outbox).ReleaseAsync(
                    "global",
                    Due,
                    1,
                    Token
                )
            );
            Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
            await transaction.RollbackAsync(Token);
        }

        await ExpectedAsync(connection, 1, 1, 0);
    }

    [Fact]
    public async Task RegisteredAsyncValidationUsesCancellableNativeReads()
    {
        string connection = await SetupAsync();
        await SeedAsync(connection);
        var interceptor = new AsyncReadsOnly();
        var services = new ServiceCollection();
        services.AddPostgresDueIntents<ContractDatabase>();
        await using var provider = services.BuildServiceProvider();
        var options = new DbContextOptionsBuilder<ContractDatabase>()
            .UseNpgsql(connection)
            .AddInterceptors(interceptor);
        options.ConfigureGloamingCapabilities<ContractDatabase>(provider);
        await using var database = new ContractDatabase(options.Options);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new PostgresDueIntents<ContractDatabase>(database, Outbox).ReleaseAsync(
            "global",
            Due,
            1,
            Token
        );
        await database.SaveChangesAsync(Token);
        int before = interceptor.Reads;
        Assert.Equal(0, await database.SaveChangesAsync(Token));
        Assert.True(interceptor.Reads >= before + 1);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            database.SaveChangesAsync(cancelled.Token)
        );
        await transaction.RollbackAsync(Token);
        await ExpectedAsync(connection, 1, 0, 0);
    }

    [Theory]
    [InlineData("{\"x\":1,\"x\":2}")]
    [InlineData("{\"outer\":[{\"x\":1,\"x\":2}]}")]
    [InlineData("{\"x\":1,\"\\u0078\":2}")]
    public async Task AmbiguousJsonCannotBecomeAnImmutableOccurrenceProposal(string json)
    {
        string connection = await SetupAsync();
        using var source = JsonDocument.Parse(json);
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            // The envelope refuses the shape, so Stage never receives it.
            Assert.Throws<JsonException>(() =>
                new PostgresDueIntents<ContractDatabase>(database, Outbox).Stage(
                    Key(),
                    Due,
                    new(Guid.NewGuid(), "route", "opaque.content", 1, source.RootElement)
                )
            );
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await ExpectedAsync(connection, 0, 0, 0);
    }

    // Staging detects only the occurrence it changes. With automatic detection off, a consumer edit
    // nobody detected stays Unchanged and the same save doesn't write it, as in native EF.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagingLeavesUndetectedConsumerEditsUnchanged(bool asynchronous)
    {
        string connection = await SetupAsync();
        await SeedAsync(connection);
        await using (var seed = Open(connection))
        {
            seed.Add(new Effect { Id = 1, Note = "stored" });
            await seed.SaveChangesAsync(Token);
        }

        await using (var database = Open(connection))
        {
            database.ChangeTracker.AutoDetectChangesEnabled = false;
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var effect = await database.Set<Effect>().SingleAsync(Token);
            effect.Note = "undetected";
            Assert.Equal(
                DueIntentSuppression.Suppressed,
                await new PostgresDueIntents<ContractDatabase>(database, Outbox).SuppressAsync(
                    Key(),
                    Token
                )
            );
            Assert.Equal(EntityState.Unchanged, database.Entry(effect).State);
            Assert.Equal(1, await SaveAsync(database, asynchronous));
            await transaction.CommitAsync(Token);
        }

        await ExpectedAsync(connection, 1, 0, 1, DueIntentState.Cancelled);
        await using var read = Open(connection);
        Assert.Equal("stored", (await read.Set<Effect>().SingleAsync(Token)).Note);
    }

    private async Task<string> SetupAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var database = Open(connection);
        await database.Database.EnsureCreatedAsync(Token);
        await database.CreateOutboxAsync(OutboxTable, Token);
        return connection;
    }

    [Theory]
    [InlineData("precision")]
    [InlineData("filtered-identity")]
    [InlineData("state-token")]
    [InlineData("state-type")]
    [InlineData("column")]
    [InlineData("scope-collation")]
    [InlineData("name-length")]
    [InlineData("check-constraint")]
    [InlineData("pending-index")]
    [InlineData("required-tenant")]
    public void UnsupportedNativeMappingsFailBeforeAnyConnection(string fault)
    {
        var options = new DbContextOptionsBuilder<FaultyDatabase>()
            .UseNpgsql("Host=unused;Database=unused;Username=unused")
            .ReplaceService<IModelCacheKeyFactory, FaultyModelKey>()
            .Options;
        using var database = new FaultyDatabase(options, fault);
        Assert.Equal(
            "Keep the DueIntentRecord table, key, columns, foreign keys, indexes and check constraints that ConfigurePostgresDueIntents maps; a context may only add indexes, check constraints and annotations.",
            Assert
                .Throws<InvalidOperationException>(() =>
                    new PostgresDueIntents<FaultyDatabase>(
                        database,
                        new PostgresOutbox<FaultyDatabase>(OutboxTable)
                    )
                )
                .Message
        );
    }

    [Theory]
    [InlineData("query-filter")]
    [InlineData("named-query-filter")]
    public async Task DeclaredQueryFiltersFailBeforeAnyConnection(string fault)
    {
        const string message =
            "Remove the query filters declared on DueIntentRecord: release locks a bounded batch before EF filters apply. Select work by scope key and restrict rows with PostgreSQL row-level security.";
        var services = new ServiceCollection();
        services.AddPostgresDueIntents<FaultyDatabase>();
        await using var provider = services.BuildServiceProvider();
        FaultyDatabase Faulty(bool registered)
        {
            var options = new DbContextOptionsBuilder<FaultyDatabase>()
                .UseNpgsql("Host=unused;Database=unused;Username=unused")
                .ReplaceService<IModelCacheKeyFactory, FaultyModelKey>();
            if (registered)
                options.ConfigureGloamingCapabilities<FaultyDatabase>(provider);

            return new(options.Options, fault);
        }

        await using var unregistered = Faulty(registered: false);
        // A failed save latches its coordinator, so each save path installs its own.
        await using var synchronous = Faulty(registered: true);
        await using var asynchronous = Faulty(registered: true);

        Assert.Equal(
            message,
            Assert
                .Throws<InvalidOperationException>(() =>
                    new PostgresDueIntents<FaultyDatabase>(
                        unregistered,
                        new PostgresOutbox<FaultyDatabase>(OutboxTable)
                    )
                )
                .Message
        );
        Assert.Equal(
            message,
            Assert.Throws<InvalidOperationException>(() => synchronous.SaveChanges()).Message
        );
        Assert.Equal(
            message,
            (
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    asynchronous.SaveChangesAsync(Token)
                )
            ).Message
        );
    }

    [Fact]
    public async Task RowSecurityHidesOccurrencesBeforeTheLockedBatch()
    {
        string connection = await SetupAsync();
        Guid visible = Guid.NewGuid();
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var intents = new PostgresDueIntents<ContractDatabase>(database, Outbox);
            for (int minutes = 1; minutes <= 2; minutes++)
                intents.Stage(
                    new("global", Guid.NewGuid(), Guid.NewGuid()),
                    Due.AddMinutes(minutes),
                    Message(tenant: "hidden")
                );

            intents.Stage(
                new("global", Guid.NewGuid(), Guid.NewGuid()),
                Due.AddMinutes(3),
                Message(visible, "admitted")
            );
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        string role = "releaser_" + Guid.NewGuid().ToString("N");
        await using (var owner = new NpgsqlConnection(connection))
        {
            await owner.OpenAsync(Token);
            await using var command = new NpgsqlCommand(
                $"""
                CREATE ROLE "{role}" LOGIN PASSWORD 'release-proof';
                GRANT USAGE ON SCHEMA timers TO "{role}";
                GRANT SELECT, INSERT, UPDATE ON timers.due_intents TO "{role}";
                GRANT SELECT, INSERT ON timers.outbox TO "{role}";
                ALTER TABLE timers.due_intents ENABLE ROW LEVEL SECURITY;
                CREATE POLICY admitted_occurrences ON timers.due_intents TO "{role}"
                    USING (tenant_key IS DISTINCT FROM 'hidden');
                """,
                owner
            );
            await command.ExecuteNonQueryAsync(Token);
        }

        string restricted = new NpgsqlConnectionStringBuilder(connection)
        {
            Username = role,
            Password = "release-proof",
        }.ConnectionString;
        await using (var database = Open(restricted))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                [visible],
                await new PostgresDueIntents<ContractDatabase>(database, Outbox).ReleaseAsync(
                    "global",
                    Due.AddHours(1),
                    maximum: 1,
                    Token
                )
            );
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var observer = Open(connection);
        var states = await observer
            .Set<DueIntentRecord>()
            .OrderBy(row => row.DueAt)
            .Select(row => row.State)
            .ToArrayAsync(Token);
        Assert.Equal(
            [DueIntentState.Pending, DueIntentState.Pending, DueIntentState.Released],
            states
        );
        Assert.Equal(visible, (await observer.Set<OutboxRow>().SingleAsync(Token)).MessageId);
    }

    [Fact]
    public void SupportedNativeModelNeedsNoDatabaseConnection()
    {
        var options = new DbContextOptionsBuilder<ContractDatabase>()
            .UseNpgsql("Host=unused;Database=unused;Username=unused")
            .Options;
        using var database = new ContractDatabase(options);
        _ = new PostgresDueIntents<ContractDatabase>(database, Outbox);
    }

    // The registered guards resolve no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddPostgresDueIntents<ContractDatabase>()
        .BuildServiceProvider();

    // The module's outbox, created from the storage DDL beside the EF schema.
    private static readonly StorageTable OutboxTable = new("timers", "outbox");
    private static readonly PostgresOutbox<ContractDatabase> Outbox = new(OutboxTable);

    // Each context gets its own options, and so its own save coordinator.
    private static ContractDatabase Open(string connection) =>
        new(
            new DbContextOptionsBuilder<ContractDatabase>()
                .UseNpgsql(connection)
                .ConfigureGloamingCapabilities<ContractDatabase>(Capabilities)
                .Options
        );

    private static DueIntentKey Key() =>
        new(
            "global",
            Guid.Parse("00000000-0000-0000-0000-000000000043"),
            Guid.Parse("00000000-0000-0000-0000-000000000044")
        );

    private static OutgoingMessage Message(Guid? id = null, string? tenant = null) =>
        new(
            id ?? Guid.NewGuid(),
            "global-route",
            "reminder.ready",
            7,
            JsonSerializer.SerializeToElement(new { literal = 43 }),
            tenant,
            correlationId: "conversation",
            causationId: "cause",
            traceParent: "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
            traceState: "vendor=value"
        );

    private static async Task SeedAsync(string connection, Guid? delivery = null)
    {
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        new PostgresDueIntents<ContractDatabase>(database, Outbox).Stage(
            Key(),
            Due,
            Message(delivery)
        );
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    private static Task<int> SaveAsync(
        ContractDatabase database,
        bool asynchronous,
        bool accept = true
    ) =>
        asynchronous
            ? database.SaveChangesAsync(accept, Token)
            : Task.FromResult(database.SaveChanges(accept));

    private static async Task ExpectedAsync(
        string connection,
        int occurrences,
        int outgoing,
        int effects,
        DueIntentState state = DueIntentState.Pending
    )
    {
        await using var database = Open(connection);
        Assert.Equal(occurrences, await database.Set<DueIntentRecord>().CountAsync(Token));
        Assert.Equal(outgoing, await database.Set<OutboxRow>().CountAsync(Token));
        Assert.Equal(effects, await database.Set<Effect>().CountAsync(Token));
        if (occurrences == 1)
            Assert.Equal(state, (await database.Set<DueIntentRecord>().SingleAsync(Token)).State);
    }

    private sealed class ContractDatabase(DbContextOptions<ContractDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.MapOutboxRows("timers", "outbox");
            model.ConfigurePostgresDueIntents("timers");
            model.Entity<Effect>().ToTable("effects", "timers").HasKey(row => row.Id);
        }
    }

    private sealed class Effect
    {
        public int Id { get; set; }
        public string? Note { get; set; }
    }

    private sealed class FaultyDatabase(DbContextOptions<FaultyDatabase> options, string fault)
        : DbContext(options)
    {
        internal string Fault => fault;

        protected override void OnModelCreating(ModelBuilder model)
        {
            var row = model.ConfigurePostgresDueIntents("timers");
            switch (fault)
            {
                case "precision":
                    row.Property(value => value.DueAt).HasPrecision(3);
                    break;
                case "filtered-identity":
                    row.HasIndex(value => value.MessageId).HasFilter("state = 1");
                    break;
                case "state-token":
                    row.Property(value => value.State).IsConcurrencyToken(false);
                    break;
                case "state-type":
                    row.Property(value => value.State).HasColumnType("text");
                    break;
                case "column":
                    row.Property(value => value.MessageName).HasColumnName("different");
                    break;
                case "scope-collation":
                    row.Property(value => value.ScopeKey).UseCollation("default");
                    break;
                case "name-length":
                    row.Property(value => value.MessageName).HasMaxLength(64);
                    break;
                case "check-constraint":
                    row.ToTable(table =>
                        table.HasCheckConstraint("ck_due_intent_state", "state > 0")
                    );
                    break;
                case "pending-index":
                    row.HasIndex(value => new
                        {
                            value.ScopeKey,
                            value.DueAt,
                            value.ScheduleId,
                            value.OccurrenceId,
                        })
                        .HasFilter(null);
                    break;
                case "required-tenant":
                    row.Property(value => value.TenantKey).IsRequired().IsConcurrencyToken();
                    break;
                case "query-filter":
                    row.HasQueryFilter(value => value.TenantKey != "hidden");
                    break;
                case "named-query-filter":
                    row.HasQueryFilter("tenant", value => value.TenantKey != "hidden");
                    break;
            }
        }
    }

    private sealed class FaultyModelKey : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) =>
            (context.GetType(), ((FaultyDatabase)context).Fault, designTime);
    }

    private sealed class AsyncReadsOnly : DbCommandInterceptor
    {
        internal int Reads { get; private set; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        ) =>
            throw new InvalidOperationException(
                "This consumer supports asynchronous native reads only."
            );

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Reads++;
            return ValueTask.FromResult(result);
        }
    }
}
