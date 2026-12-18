using System.Data.Common;
using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.Json;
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

namespace Gloaming.Messaging.ContributionsPostgres.IntegrationTests;

public sealed class ContributionTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Due = new(2026, 11, 5, 0, 0, 0, TimeSpan.Zero);
    private static readonly ContributionSetKey Key = new(
        "technical",
        Guid.Parse("00000000-0000-0000-0000-000000000071"),
        Guid.Parse("00000000-0000-0000-0000-000000000072")
    );
    private static readonly Guid CompleteId = Guid.Parse("00000000-0000-0000-0000-000000000073");
    private static readonly Guid SignalId = Guid.Parse("00000000-0000-0000-0000-000000000074");
    private static readonly Guid TimeoutId = Guid.Parse("00000000-0000-0000-0000-000000000075");
    private static readonly string[] AllExpected = ["a", "b"];
    private const string Filtered = "filtered";

    [Fact]
    public async Task MaximumPayloadDepthSurvivesRetainedDefinitionAndCompletion()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using (var database = Open(connection))
        {
            await database.Database.EnsureCreatedAsync(Token);
            await database.CreateOutboxAsync(OutboxTable, Token);
        }

        string json = new string('[', 64) + "1" + new string(']', 64);
        using var document = JsonDocument.Parse(json);
        var completion = new OutgoingMessage(
            CompleteId,
            "selected-route",
            "consumer.completed",
            1,
            document.RootElement
        );
        var definition = new ContributionSetDefinition(["a"], 1, completion, null);
        await WriteAsync(connection, database =>
        {
            new PostgresContributionSets<ContributionDatabase>(database, Outbox).Register(
                Key,
                definition
            );
            return Task.FromResult(true);
        });
        var value = new ContributionValue("deep", 1, document.RootElement);
        Assert.Equal(ContributionResult.Completed, await AddAsync(connection, "a", value));
        Assert.Equal(ContributionResult.Duplicate, await AddAsync(connection, "a", value));
        await using var read = Open(connection);
        Assert.True(
            JsonElement.DeepEquals(
                document.RootElement,
                (await read.Set<OutboxRow>().SingleAsync(Token)).Payload
            )
        );

        using var tooDeep = JsonDocument.Parse(
            "[" + json + "]",
            new JsonDocumentOptions { MaxDepth = 65 }
        );
        Assert.ThrowsAny<JsonException>(() =>
            new ContributionValue("deep", 1, tooDeep.RootElement)
        );
    }

    // The locked generation read tracks its row whatever the context's query tracking default,
    // so additions and timeouts save under NoTracking defaults too.
    [Theory]
    [InlineData(false, QueryTrackingBehavior.TrackAll)]
    [InlineData(true, QueryTrackingBehavior.TrackAll)]
    [InlineData(false, QueryTrackingBehavior.NoTracking)]
    [InlineData(true, QueryTrackingBehavior.NoTracking)]
    [InlineData(false, QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    [InlineData(true, QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    public async Task ExactExpectedIdentitiesCompleteOnceAndRetainOpaqueContents(
        bool timeout,
        QueryTrackingBehavior tracking
    )
    {
        string connection = await SetupAsync(timeout);
        Assert.Equal(
            ContributionResult.Accepted,
            await AddAsync(connection, "a", Value(17), tracking)
        );
        await ExpectedAsync(connection, ContributionSetState.Open, 1, 0, timeout);
        Assert.Equal(
            ContributionResult.Completed,
            await AddAsync(connection, "b", Value(23), tracking)
        );
        Assert.Equal(
            ContributionResult.Duplicate,
            await AddAsync(connection, "a", Value(17), tracking)
        );
        Assert.Equal(
            ContributionResult.Duplicate,
            await AddAsync(connection, "b", Value(23), tracking)
        );
        await Assert.ThrowsAsync<ContributionConflictException>(() =>
            AddAsync(connection, "a", Value(18), tracking)
        );
        await ExpectedAsync(connection, ContributionSetState.Completed, 2, 1, timeout);
        await using var read = Open(connection);
        var message = await read.Set<OutboxRow>().SingleAsync(Token);
        Assert.Equal(CompleteId, message.MessageId);
        Assert.Null(message.TenantKey);
        Assert.Equal("consumer.completed", message.MessageName);
        Assert.Equal(99, message.SchemaVersion);
        Assert.Equal("retained", message.Payload.GetProperty("body").GetString());
        Assert.Equal("conversation", message.CorrelationId);
        Assert.Equal("cause", message.CausationId);
        Assert.Equal("vendor=old", message.TraceState);
        var head = await read.Set<ContributionSetRecord>().SingleAsync(Token);
        using var expected = JsonDocument.Parse(
            "{\"Protocol\":1,\"Identities\":[\"a\",\"b\"],\"Required\":2}"
        );
        using var actual = JsonDocument.Parse(head.Expected);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
        Assert.Equal(3, head.Revision);
        Assert.All(await read.Set<ContributionRecord>().ToArrayAsync(Token), row =>
            Assert.Equal(7, row.SchemaVersion)
        );
    }

    [Fact]
    public async Task UnexpectedContributorAndChangedContractIdentityDoNotAdvanceProgress()
    {
        string connection = await SetupAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => AddAsync(connection, "A", Value(17)));
        Assert.Equal(ContributionResult.Accepted, await AddAsync(connection, "a", Value(17)));
        await Assert.ThrowsAsync<ContributionConflictException>(() =>
            AddAsync(connection, "a", new("other-name", 7, Value(17).Payload))
        );
        await Assert.ThrowsAsync<ContributionConflictException>(() =>
            AddAsync(connection, "a", new("consumer.content", 8, Value(17).Payload))
        );
        await ExpectedAsync(connection, ContributionSetState.Open, 1, 0, true);
    }

    [Fact]
    public async Task ContributionOwnsItsPayloadAndDefinitionFreezesTheExplicitSet()
    {
        var identities = new[] { "b", "a" };
        var definition = Definition(true, identities);
        identities[0] = "wrong";
        Assert.Equal(AllExpected, definition.Expected);
        using var source = JsonDocument.Parse("{\"value\":17}");
        var contribution = new ContributionValue("consumer.content", 7, source.RootElement);
        source.Dispose();
        string connection = await SetupAsync();
        Assert.Equal(ContributionResult.Accepted, await AddAsync(connection, "a", contribution));
        await using var read = Open(connection);
        Assert.Equal(
            17,
            (await read.Set<ContributionRecord>().SingleAsync(Token))
                .Payload.GetProperty("value")
                .GetInt32()
        );
    }

    [Fact]
    public async Task RetainedOutcomeEnvelopesKeepTheirStoredPropertyNames()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using (var database = Open(connection))
        {
            await database.Database.EnsureCreatedAsync(Token);
            await database.CreateOutboxAsync(OutboxTable, Token);
        }

        var signal = new OutgoingMessage(
            SignalId,
            "selected-route",
            "consumer.timeout-signal",
            2,
            JsonSerializer.SerializeToElement(new { body = "retained" }),
            "tenant"
        );
        var definition = new ContributionSetDefinition(
            AllExpected,
            2,
            Message(CompleteId, "consumer.completed"),
            new(Due, signal, Message(TimeoutId, "consumer.timed-out"))
        );
        await WriteAsync(connection, database =>
        {
            new PostgresContributionSets<ContributionDatabase>(database, Outbox).Register(
                Key,
                definition
            );
            return Task.FromResult(true);
        });

        await using var read = new NpgsqlConnection(connection);
        await read.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            "SELECT completion::text, timeout_signal::text FROM joining.contribution_sets",
            read
        );
        await using var row = await command.ExecuteReaderAsync(Token);
        Assert.True(await row.ReadAsync(Token));
        Assert.Equal(
            """{"Message": {"Payload": {"body": "retained"}, "RouteKey": "selected-route", "MessageId": "00000000-0000-0000-0000-000000000073", "TenantKey": null, "TraceState": "vendor=old", "CausationId": "cause", "MessageName": "consumer.completed", "TraceParent": "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01", "CorrelationId": "conversation", "SchemaVersion": 99}, "Protocol": 1}""",
            row.GetString(0)
        );
        Assert.Equal(
            """{"Message": {"Payload": {"body": "retained"}, "RouteKey": "selected-route", "MessageId": "00000000-0000-0000-0000-000000000074", "TenantKey": "tenant", "TraceState": null, "CausationId": null, "MessageName": "consumer.timeout-signal", "TraceParent": null, "CorrelationId": null, "SchemaVersion": 2}, "Protocol": 1}""",
            row.GetString(1)
        );
    }

    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    [InlineData(QueryTrackingBehavior.NoTrackingWithIdentityResolution)]
    public async Task EligibleTimeoutClosesOnceAndRejectsNewArrivals(QueryTrackingBehavior tracking)
    {
        string connection = await SetupAsync();
        Assert.Equal(
            ContributionTimeoutResult.NotDue,
            await TimeoutAsync(connection, Due.AddTicks(-10), tracking)
        );
        Assert.Equal(
            ContributionTimeoutResult.TimedOut,
            await TimeoutAsync(connection, Due, tracking)
        );
        Assert.Equal(
            ContributionTimeoutResult.AlreadyTimedOut,
            await TimeoutAsync(connection, Due.AddDays(1), tracking)
        );
        Assert.Equal(
            ContributionResult.AlreadyTimedOut,
            await AddAsync(connection, "a", Value(17), tracking)
        );
        await ExpectedAsync(connection, ContributionSetState.TimedOut, 0, 1, true);
        await using var read = Open(connection);
        Assert.Equal(TimeoutId, (await read.Set<OutboxRow>().SingleAsync(Token)).MessageId);
    }

    [Fact]
    public async Task AlreadyReleasedTimeoutSignalMustRecheckRetainedCompletionAndCannotRecallIt()
    {
        string connection = await SetupAsync();
        await WriteAsync(connection, async database =>
        {
            Assert.Equal(
                SignalId,
                Assert.Single(
                    await new PostgresDueIntents<ContributionDatabase>(
                        database,
                        Outbox
                    ).ReleaseAsync(Key.ScopeKey, Due, 1, Token)
                )
            );
            return true;
        });
        await AddAsync(connection, "a", Value(17));
        Assert.Equal(ContributionResult.Completed, await AddAsync(connection, "b", Value(23)));
        Assert.Equal(
            ContributionTimeoutResult.AlreadyCompleted,
            await TimeoutAsync(connection, Due)
        );
        await ExpectedAsync(
            connection,
            ContributionSetState.Completed,
            2,
            2,
            true,
            DueIntentState.Released
        );
        await using var read = Open(connection);
        Assert.Equal(
            new[] { CompleteId, SignalId },
            await read.Set<OutboxRow>().Select(row => row.MessageId).Order().ToArrayAsync(Token)
        );
    }

    [Fact]
    public async Task TwoRacingContributorsRetainBothAndOnlyOneCompletion()
    {
        string connection = await SetupAsync();
        await using var first = Open(connection);
        await using var transaction = await first.Database.BeginTransactionAsync(Token);
        Assert.Equal(
            ContributionResult.Accepted,
            await new PostgresContributionSets<ContributionDatabase>(first, Outbox).AddAsync(
                Key,
                "a",
                Value(17),
                Token
            )
        );
        var second = AddAsync(connection, "b", Value(23));
        await WaitForLockAsync(connection);
        Assert.False(second.IsCompleted);
        await first.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        Assert.Equal(ContributionResult.Completed, await second);
        await ExpectedAsync(connection, ContributionSetState.Completed, 2, 1, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RacingEqualOrChangedAttemptsCompareRetainedContent(bool changed)
    {
        string connection = await SetupAsync();
        await using var first = Open(connection);
        await using var transaction = await first.Database.BeginTransactionAsync(Token);
        await new PostgresContributionSets<ContributionDatabase>(first, Outbox).AddAsync(
            Key,
            "a",
            Value(17),
            Token
        );
        var second = AddAsync(connection, "a", Value(changed ? 18 : 17));
        await WaitForLockAsync(connection);
        await first.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        if (changed)
            await Assert.ThrowsAsync<ContributionConflictException>(() => second);
        else
            Assert.Equal(ContributionResult.Duplicate, await second);

        await ExpectedAsync(connection, ContributionSetState.Open, 1, 0, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LastArrivalAndEligibleTimeoutHaveOneLockedWinner(bool timeoutFirst)
    {
        string connection = await SetupAsync();
        await AddAsync(connection, "a", Value(17));
        await using var first = Open(connection);
        await using var transaction = await first.Database.BeginTransactionAsync(Token);
        var sets = new PostgresContributionSets<ContributionDatabase>(first, Outbox);
        Task<ContributionResult>? arrival = null;
        Task<ContributionTimeoutResult>? timeout = null;
        if (timeoutFirst)
        {
            Assert.Equal(
                ContributionTimeoutResult.TimedOut,
                await sets.TimeoutAsync(Key, Due, Token)
            );
            arrival = AddAsync(connection, "b", Value(23));
        }
        else
        {
            Assert.Equal(
                ContributionResult.Completed,
                await sets.AddAsync(Key, "b", Value(23), Token)
            );
            timeout = TimeoutAsync(connection, Due);
        }

        await WaitForLockAsync(connection);
        await first.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        if (timeoutFirst)
            Assert.Equal(ContributionResult.AlreadyTimedOut, await arrival!);
        else
            Assert.Equal(ContributionTimeoutResult.AlreadyCompleted, await timeout!);

        await ExpectedAsync(
            connection,
            timeoutFirst ? ContributionSetState.TimedOut : ContributionSetState.Completed,
            timeoutFirst ? 1 : 2,
            1,
            true
        );
        await using var read = Open(connection);
        Assert.Equal(
            timeoutFirst ? TimeoutId : CompleteId,
            (await read.Set<OutboxRow>().SingleAsync(Token)).MessageId
        );
    }

    [Theory]
    [InlineData(false, "head")]
    [InlineData(true, "head")]
    [InlineData(false, "content")]
    [InlineData(true, "content")]
    [InlineData(false, "timer")]
    [InlineData(true, "timer")]
    [InlineData(false, "accept")]
    [InlineData(true, "accept")]
    [InlineData(false, "detach")]
    [InlineData(true, "detach")]
    [InlineData(false, "original-state")]
    [InlineData(true, "original-state")]
    public async Task EveryCompletionParticipantAndItsOriginalValuesMustSurviveNativeSave(
        bool asynchronous,
        string fault
    )
    {
        string connection = await SetupAsync();
        await AddAsync(connection, "a", Value(17));
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new PostgresContributionSets<ContributionDatabase>(database, Outbox).AddAsync(
            Key,
            "b",
            Value(23),
            Token
        );
        if (fault == "head")
            database.ChangeTracker.Entries<ContributionSetRecord>().Single().State =
                EntityState.Unchanged;
        else if (fault == "content")
            database.ChangeTracker.Entries<ContributionRecord>().Single().State =
                EntityState.Unchanged;
        else if (fault == "timer")
            database.ChangeTracker.Entries<DueIntentRecord>().Single().State =
                EntityState.Unchanged;
        else if (fault == "accept")
            database.ChangeTracker.AcceptAllChanges();
        else if (fault == "detach")
            database.ChangeTracker.Entries<ContributionSetRecord>().Single().State =
                EntityState.Detached;
        else
        {
            var state = database
                .ChangeTracker.Entries<ContributionSetRecord>()
                .Single()
                .Property(row => row.State);
            state.OriginalValue = state.CurrentValue;
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveAsync(database, asynchronous)
        );
        await transaction.RollbackAsync(Token);
        await ExpectedAsync(connection, ContributionSetState.Open, 1, 0, true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GenuineSavedCompletionSupportsExplicitAcceptanceAndRepeatedNativeSaves(
        bool asynchronous,
        bool accept
    )
    {
        string connection = await SetupAsync();
        await AddAsync(connection, "a", Value(17));
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new PostgresContributionSets<ContributionDatabase>(database, Outbox).AddAsync(
            Key,
            "b",
            Value(23),
            Token
        );
        Assert.Equal(3, await SaveAsync(database, asynchronous, accept));
        if (!accept)
            database.ChangeTracker.AcceptAllChanges();

        Assert.Equal(0, await SaveAsync(database, asynchronous));
        await transaction.CommitAsync(Token);
        await ExpectedAsync(connection, ContributionSetState.Completed, 2, 1, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndoneSavepointCannotMasqueradeAsStoredCompletion(bool asynchronous)
    {
        string connection = await SetupAsync();
        await AddAsync(connection, "a", Value(17));
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await transaction.CreateSavepointAsync("before", Token);
        await new PostgresContributionSets<ContributionDatabase>(database, Outbox).AddAsync(
            Key,
            "b",
            Value(23),
            Token
        );
        await SaveAsync(database, asynchronous);
        await transaction.RollbackToSavepointAsync("before", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveAsync(database, asynchronous)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConstraintFailureRollsBackEveryCompletionEffectAndFreshRecoveryWorks(
        bool asynchronous
    )
    {
        string connection = await SetupAsync();
        await AddAsync(connection, "a", Value(17));
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await new PostgresContributionSets<ContributionDatabase>(database, Outbox).AddAsync(
                Key,
                "b",
                Value(23),
                Token
            );
            database.Add(new ConsumerEffect { Id = 1 });
            var error = await Assert.ThrowsAsync<DbUpdateException>(() =>
                SaveAsync(database, asynchronous)
            );
            Assert.Equal(
                PostgresErrorCodes.NotNullViolation,
                Assert.IsType<PostgresException>(error.InnerException).SqlState
            );
            await transaction.RollbackAsync(Token);
        }

        await ExpectedAsync(connection, ContributionSetState.Open, 1, 0, true);
        Assert.Equal(ContributionResult.Completed, await AddAsync(connection, "b", Value(23)));
        await ExpectedAsync(connection, ContributionSetState.Completed, 2, 1, true);
    }

    // A caller transaction that ends without commit, including through process death after
    // the save, leaves the set open; a fresh timeout then closes it with its original notice.
    [Fact]
    public async Task RolledBackTimeoutLeavesTheSetOpenAndAFreshTimeoutClosesIt()
    {
        string connection = await SetupAsync();
        Assert.Equal(ContributionResult.Accepted, await AddAsync(connection, "a", Value(17)));
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                ContributionTimeoutResult.TimedOut,
                await new PostgresContributionSets<ContributionDatabase>(
                    database,
                    Outbox
                ).TimeoutAsync(Key, Due, Token)
            );
            await database.SaveChangesAsync(Token);
            await transaction.RollbackAsync(Token);
        }

        await ExpectedAsync(connection, ContributionSetState.Open, 1, 0, true);
        Assert.Equal(ContributionTimeoutResult.TimedOut, await TimeoutAsync(connection, Due));
        await ExpectedAsync(connection, ContributionSetState.TimedOut, 1, 1, true);
        await using var read = Open(connection);
        Assert.Equal(TimeoutId, (await read.Set<OutboxRow>().SingleAsync(Token)).MessageId);
    }

    [Fact]
    public async Task LostCompletionCommitResponseRecoversRetainedIdentityWithoutAnotherNotice()
    {
        string connection = await SetupAsync();
        await AddAsync(connection, "a", Value(17));
        await using (var database = Open(connection, new LoseResponse()))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                ContributionResult.Completed,
                await new PostgresContributionSets<ContributionDatabase>(database, Outbox).AddAsync(
                    Key,
                    "b",
                    Value(23),
                    Token
                )
            );
            await database.SaveChangesAsync(Token);
            await Assert.ThrowsAsync<IOException>(() => transaction.CommitAsync(Token));
        }

        Assert.Equal(ContributionResult.Duplicate, await AddAsync(connection, "b", Value(23)));
        await ExpectedAsync(connection, ContributionSetState.Completed, 2, 1, true);
        await using var read = Open(connection);
        Assert.Equal(CompleteId, (await read.Set<OutboxRow>().SingleAsync(Token)).MessageId);
    }

    [Fact]
    public async Task ConsumerSelectedMinimumCompletesWithoutAdmittingLateUnrecordedContent()
    {
        string connection = await SetupAsync(false, ["a", "b", "c"], 2);
        Assert.Equal(ContributionResult.Accepted, await AddAsync(connection, "c", Value(31)));
        Assert.Equal(ContributionResult.Completed, await AddAsync(connection, "a", Value(17)));
        Assert.Equal(
            ContributionResult.AlreadyCompleted,
            await AddAsync(connection, "b", Value(23))
        );
        Assert.Equal(ContributionResult.Duplicate, await AddAsync(connection, "a", Value(17)));
        await ExpectedAsync(connection, ContributionSetState.Completed, 2, 1, false);
    }

    // The retained outcome keeps the definition's tenant; it is not the set's scope key.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedOutcomeNoticeKeepsItsOwnTenantKey(bool timeout)
    {
        string connection = await SetupAsync(tenant: "outcome-tenant");
        if (timeout)
            Assert.Equal(ContributionTimeoutResult.TimedOut, await TimeoutAsync(connection, Due));
        else
        {
            await AddAsync(connection, "a", Value(17));
            Assert.Equal(ContributionResult.Completed, await AddAsync(connection, "b", Value(23)));
        }

        await using var read = Open(connection);
        var message = await read.Set<OutboxRow>().SingleAsync(Token);
        Assert.Equal(timeout ? TimeoutId : CompleteId, message.MessageId);
        Assert.Equal("outcome-tenant", message.TenantKey);
        Assert.NotEqual(Key.ScopeKey, message.TenantKey);
    }

    [Fact]
    public async Task IdenticalKeysInSeparateSchemasKeepTheirOwnProgressAndNotice()
    {
        string connection = await SetupAsync(timeout: false);
        await using (var separate = OpenSeparate(connection))
        {
            await separate.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(Token);
            await separate.CreateOutboxAsync(SeparateOutboxTable, Token);
        }

        await WriteSeparateAsync(connection, database =>
        {
            new PostgresContributionSets<SeparateDatabase>(database, SeparateOutbox).Register(
                Key,
                Definition(false)
            );
            return Task.FromResult(true);
        });
        Assert.Equal(ContributionResult.Accepted, await AddAsync(connection, "a", Value(17)));
        foreach (
            (string contributor, ContributionResult expected) in new[]
            {
                ("a", ContributionResult.Accepted),
                ("b", ContributionResult.Completed),
            }
        )
            Assert.Equal(
                expected,
                await WriteSeparateAsync(connection, database =>
                    new PostgresContributionSets<SeparateDatabase>(
                        database,
                        SeparateOutbox
                    ).AddAsync(Key, contributor, Value(17), Token)
                )
            );

        await ExpectedAsync(connection, ContributionSetState.Open, 1, 0, false);
        await using var read = OpenSeparate(connection);
        Assert.Equal(
            ContributionSetState.Completed,
            (await read.Set<ContributionSetRecord>().SingleAsync(Token)).State
        );
        Assert.Equal(2, await read.Set<ContributionRecord>().CountAsync(Token));
        Assert.Equal(CompleteId, (await read.Set<OutboxRow>().SingleAsync(Token)).MessageId);
    }

    [Theory]
    [InlineData("{\"x\":1,\"x\":2}")]
    [InlineData("{\"outer\":[{\"x\":1,\"x\":2}]}")]
    [InlineData("{\"x\":1,\"\\u0078\":2}")]
    public async Task AmbiguousJsonIsRejectedBeforeContentOrTerminalTemplatesCanBeStaged(
        string text
    )
    {
        using var ambiguous = JsonDocument.Parse(text);
        string connection = await SetupAsync();
        var rejected = await Assert.ThrowsAsync<JsonException>(() =>
            WriteAsync(connection, database =>
                new PostgresContributionSets<ContributionDatabase>(database, Outbox).AddAsync(
                    Key,
                    "a",
                    new("consumer.content", 7, ambiguous.RootElement),
                    Token
                )
            )
        );
        Assert.Equal(
            "The contribution payload repeats a property name within one object, and PostgreSQL JSONB keeps only the last one.",
            rejected.Message
        );
        // Terminal templates are envelopes, so no definition or timeout can hold this shape.
        Assert.Throws<JsonException>(() =>
            new OutgoingMessage(Guid.NewGuid(), "route", "notice", 1, ambiguous.RootElement)
        );
        await ExpectedAsync(connection, ContributionSetState.Open, 0, 0, true);
    }

    // Each value, and each retained notice, is bounded by the UTF-8 bytes of its JSON text as
    // given, 1 MiB by default: one byte more is refused before staging, and a value of exactly
    // the budget is accepted and read back by later additions.
    [Fact]
    public async Task ContributionBeyondTheBudgetIsRefusedBeforeStagingAndOneAtTheBudgetIsAccepted()
    {
        string connection = await SetupAsync();
        using var within = JsonDocument.Parse(Text(JsonAdmission.DefaultMaximumBytes));
        using var over = JsonDocument.Parse(Text(JsonAdmission.DefaultMaximumBytes + 1));

        var refused = await Assert.ThrowsAsync<JsonException>(() =>
            WriteAsync(connection, database =>
                new PostgresContributionSets<ContributionDatabase>(database, Outbox).AddAsync(
                    Key,
                    "a",
                    new("text", 1, over.RootElement),
                    Token
                )
            )
        );
        Assert.Equal(
            "The contribution payload exceeds 1048576 bytes of JSON text.",
            refused.Message
        );
        await ExpectedAsync(connection, ContributionSetState.Open, 0, 0, true);

        Assert.Equal(
            ContributionResult.Accepted,
            await AddAsync(connection, "a", new("text", 1, within.RootElement))
        );
        Assert.Equal(
            ContributionResult.Duplicate,
            await AddAsync(connection, "a", new("text", 1, within.RootElement))
        );
        Assert.Equal(ContributionResult.Completed, await AddAsync(connection, "b", Value(23)));
        await ExpectedAsync(connection, ContributionSetState.Completed, 2, 1, true);
    }

    [Theory]
    [InlineData("completion")]
    [InlineData("signal")]
    [InlineData("outcome")]
    public async Task ARetainedNoticeBeyondTheBudgetIsRefusedAtRegistration(string notice)
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using (var database = Open(connection))
        {
            await database.Database.EnsureCreatedAsync(Token);
            await database.CreateOutboxAsync(OutboxTable, Token);
        }

        using var over = JsonDocument.Parse(Text(JsonAdmission.DefaultMaximumBytes + 1));
        OutgoingMessage Notice(Guid id, string kind) =>
            notice == kind
                ? new(id, "selected-route", "consumer.notice", 1, over.RootElement)
                : Message(id, "consumer.notice");
        var definition = new ContributionSetDefinition(
            AllExpected,
            AllExpected.Length,
            Notice(CompleteId, "completion"),
            new(Due, Notice(SignalId, "signal"), Notice(TimeoutId, "outcome"))
        );

        var refused = await Assert.ThrowsAsync<JsonException>(() =>
            WriteAsync(connection, database =>
            {
                new PostgresContributionSets<ContributionDatabase>(database, Outbox).Register(
                    Key,
                    definition
                );
                return Task.FromResult(true);
            })
        );
        Assert.Equal("The message payload exceeds 1048576 bytes of JSON text.", refused.Message);
    }

    // A JSON array holding one string, exactly the given number of UTF-8 bytes long.
    private static string Text(int bytes) => $"[\"{new string('x', bytes - 4)}\"]";

    // PostgreSQL renders a retained notice with a space after every ',' and ':'. The completing
    // addition and the timeout enqueue it without that whitespace, so a notice registered just
    // within the budget reaches an outbox with the same budget, its strings intact.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANoticeJustWithinTheBudgetIsEnqueuedWithoutTheRenderedWhitespace(bool timeout)
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using (var database = Open(connection))
        {
            await database.Database.EnsureCreatedAsync(Token);
            await database.CreateOutboxAsync(OutboxTable, Token);
        }

        const string prefix = """{"note":"a, b: \"c d\" \\ e","items":[""";
        int remaining = JsonAdmission.DefaultMaximumBytes - 1 - prefix.Length - "]}".Length;
        string first = remaining % 2 == 0 ? "10" : "0";
        using var payload = JsonDocument.Parse(
            prefix
                + first
                + string.Concat(Enumerable.Repeat(",0", (remaining - first.Length) / 2))
                + "]}"
        );
        Assert.Equal(
            JsonAdmission.DefaultMaximumBytes - 1,
            payload.RootElement.GetRawText().Length
        );
        var notice = new OutgoingMessage(
            timeout ? TimeoutId : CompleteId,
            "selected-route",
            "consumer.notice",
            1,
            payload.RootElement
        );
        var definition = new ContributionSetDefinition(
            ["a"],
            1,
            timeout ? Message(CompleteId, "consumer.completed") : notice,
            new(
                Due,
                Message(SignalId, "consumer.timeout-signal"),
                timeout ? notice : Message(TimeoutId, "consumer.timed-out")
            )
        );
        await WriteAsync(connection, database =>
        {
            new PostgresContributionSets<ContributionDatabase>(database, Outbox).Register(
                Key,
                definition
            );
            return Task.FromResult(true);
        });

        if (timeout)
            Assert.Equal(ContributionTimeoutResult.TimedOut, await TimeoutAsync(connection, Due));
        else
            Assert.Equal(ContributionResult.Completed, await AddAsync(connection, "a", Value(1)));

        await using var read = Open(connection);
        var outgoing = await read.Set<OutboxRow>().SingleAsync(Token);
        Assert.Equal(notice.MessageId, outgoing.MessageId);
        Assert.True(JsonElement.DeepEquals(payload.RootElement, outgoing.Payload));
        Assert.Equal("a, b: \"c d\" \\ e", outgoing.Payload.GetProperty("note").GetString());
    }

    // Both are valid JSON within the budget that PostgreSQL JSONB refuses to store: 16,384
    // fraction digits exceed numeric's 16,383, and jsonb text cannot hold NUL.
    [Theory]
    [InlineData("[1e-16384]")]
    [InlineData("""["\u0000"]""")]
    public async Task UnstorableContributionValueIsRefusedBeforeStaging(string text)
    {
        using var unstorable = JsonDocument.Parse(text);
        string connection = await SetupAsync();

        await Assert.ThrowsAsync<JsonException>(() =>
            WriteAsync(connection, database =>
                new PostgresContributionSets<ContributionDatabase>(database, Outbox).AddAsync(
                    Key,
                    "a",
                    new("consumer.content", 7, unstorable.RootElement),
                    Token
                )
            )
        );
        await ExpectedAsync(connection, ContributionSetState.Open, 0, 0, true);
    }

    [Fact]
    public async Task AcceptedJsonValueRetriesIgnoreObjectOrderAndNumericFormatting()
    {
        string connection = await SetupAsync();
        using var first = JsonDocument.Parse("{\"b\":[2],\"a\":1.0}");
        using var again = JsonDocument.Parse("{\"a\":1,\"b\":[2.0]}");
        Assert.Equal(
            ContributionResult.Accepted,
            await AddAsync(connection, "a", new("values", 1, first.RootElement))
        );
        Assert.Equal(
            ContributionResult.Duplicate,
            await AddAsync(connection, "a", new("values", 1, again.RootElement))
        );
        await ExpectedAsync(connection, ContributionSetState.Open, 1, 0, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TemplatesPostgresCannotStoreAreRejectedBeforeRegistration(bool scalarNul)
    {
        string connection = await SetupAsync(false);
        using var number = JsonDocument.Parse("1e1000000");
        // Envelope construction rejects a completion PostgreSQL cannot store, so no such
        // template reaches registration or SaveChanges.
        if (scalarNul)
            Assert.Throws<ArgumentException>(() =>
                new OutgoingMessage(
                    Guid.NewGuid(),
                    "bad\0route",
                    "complete",
                    1,
                    JsonSerializer.SerializeToElement(new { valid = true })
                )
            );
        else
            Assert.ThrowsAny<JsonException>(() =>
                new OutgoingMessage(Guid.NewGuid(), "route", "complete", 1, number.RootElement)
            );

        await ExpectedAsync(connection, ContributionSetState.Open, 0, 0, false);
        await using var read = Open(connection);
        Assert.Equal(1, await read.Set<ContributionSetRecord>().CountAsync(Token));
        Assert.Throws<ArgumentException>(() =>
            new ContributionSetDefinition(
                ["valid", "invalid\0identity"],
                2,
                Message(Guid.NewGuid(), "notice"),
                null
            )
        );
    }

    [Fact]
    public async Task ActuallyBlockedContributionCancellationLeavesItsGenerationRecoverable()
    {
        string connection = await SetupAsync();
        await using var first = Open(connection);
        await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        await new PostgresContributionSets<ContributionDatabase>(first, Outbox).AddAsync(
            Key,
            "a",
            Value(17),
            Token
        );
        await using var second = Open(connection);
        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var blocked = new PostgresContributionSets<ContributionDatabase>(second, Outbox).AddAsync(
            Key,
            "b",
            Value(23),
            cancelled.Token
        );
        await WaitForLockAsync(connection);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
        await secondTransaction.RollbackAsync(Token);
        await firstTransaction.RollbackAsync(Token);
        await ExpectedAsync(connection, ContributionSetState.Open, 0, 0, true);
        Assert.Equal(ContributionResult.Accepted, await AddAsync(connection, "a", Value(17)));
        Assert.Equal(ContributionResult.Completed, await AddAsync(connection, "b", Value(23)));
    }

    [Theory]
    [InlineData("set-filter", Filtered)]
    [InlineData("content-filter", Filtered)]
    [InlineData("set-key", nameof(ContributionSetRecord))]
    [InlineData("content-key", nameof(ContributionRecord))]
    [InlineData("revision-token", nameof(ContributionSetRecord))]
    [InlineData("completion-type", nameof(ContributionSetRecord))]
    [InlineData("roster-type", nameof(ContributionSetRecord))]
    [InlineData("deadline-precision", nameof(ContributionSetRecord))]
    [InlineData("content-column", nameof(ContributionRecord))]
    [InlineData("contributor-collation", nameof(ContributionRecord))]
    [InlineData("foreign-key", nameof(ContributionRecord))]
    [InlineData("name-length", nameof(ContributionRecord))]
    [InlineData("set-check-constraint", nameof(ContributionSetRecord))]
    public void IncompatibleContributionModelsFailBeforeAnyConnection(string fault, string record)
    {
        using var database = new FaultyDatabase(
            new DbContextOptionsBuilder<FaultyDatabase>()
                .UseNpgsql("Host=unused;Database=unused;Username=unused")
                .ReplaceService<IModelCacheKeyFactory, FaultyModelKey>()
                .Options,
            fault
        );
        Assert.Equal(
            record == Filtered
                ? "Contribution sets and contributions accept no query filters."
                : $"Keep the {record} table, key, columns, foreign keys, indexes and check constraints that ConfigurePostgresContributions maps; a context may only add indexes, check constraints and annotations.",
            Assert
                .Throws<InvalidOperationException>(() =>
                    new PostgresContributionSets<FaultyDatabase>(
                        database,
                        new PostgresOutbox<FaultyDatabase>(OutboxTable)
                    )
                )
                .Message
        );
    }

    [Fact]
    public void SupportedContributionModelNeedsNoNativeConnection()
    {
        using var database = Open("Host=unused;Database=unused;Username=unused");
        _ = new PostgresContributionSets<ContributionDatabase>(database, Outbox);
    }

    [Fact]
    public async Task RegisteredAsyncGuardsUseCancellableNativeStoredParticipantReads()
    {
        string connection = await SetupAsync();
        await AddAsync(connection, "a", Value(17));
        var services = new ServiceCollection();
        services.AddPostgresContributions<RegisteredDatabase>();
        await using var provider = services.BuildServiceProvider();
        var interceptor = new AsyncReadsOnly();
        var options = new DbContextOptionsBuilder<RegisteredDatabase>()
            .UseNpgsql(connection)
            .AddInterceptors(interceptor);
        options.ConfigureGloamingCapabilities<RegisteredDatabase>(provider);
        await using var database = new RegisteredDatabase(options.Options);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await new PostgresContributionSets<RegisteredDatabase>(
            database,
            new PostgresOutbox<RegisteredDatabase>(OutboxTable)
        ).AddAsync(Key, "b", Value(23), Token);
        await database.SaveChangesAsync(Token);
        int before = interceptor.Reads;
        Assert.Equal(0, await database.SaveChangesAsync(Token));
        Assert.Equal(before + 3, interceptor.Reads);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            database.SaveChangesAsync(cancelled.Token)
        );
        await transaction.RollbackAsync(Token);
        await ExpectedAsync(connection, ContributionSetState.Open, 1, 0, true);
    }

    private async Task<string> SetupAsync(
        bool timeout = true,
        string[]? expected = null,
        int? required = null,
        string? tenant = null
    )
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using (var database = Open(connection))
        {
            await database.Database.EnsureCreatedAsync(Token);
            await database.CreateOutboxAsync(OutboxTable, Token);
        }

        await WriteAsync(connection, database =>
        {
            new PostgresContributionSets<ContributionDatabase>(database, Outbox).Register(
                Key,
                Definition(timeout, expected, required, tenant)
            );
            return Task.FromResult(true);
        });
        return connection;
    }

    private static ContributionSetDefinition Definition(
        bool timeout,
        string[]? expected = null,
        int? required = null,
        string? tenant = null
    ) =>
        new(
            expected ?? AllExpected,
            required ?? (expected ?? AllExpected).Length,
            Message(CompleteId, "consumer.completed", tenant),
            timeout
                ? new(
                    Due,
                    Message(SignalId, "consumer.timeout-signal", tenant),
                    Message(TimeoutId, "consumer.timed-out", tenant)
                )
                : null
        );

    private static OutgoingMessage Message(Guid id, string name, string? tenant = null) =>
        new(
            id,
            "selected-route",
            name,
            99,
            JsonSerializer.SerializeToElement(new { body = "retained" }),
            tenant,
            correlationId: "conversation",
            causationId: "cause",
            traceParent: "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
            traceState: "vendor=old"
        );

    private static ContributionValue Value(int value) =>
        new("consumer.content", 7, JsonSerializer.SerializeToElement(new { value }));

    // Each schema's outbox, created from the storage DDL beside the EF schema.
    private static readonly StorageTable OutboxTable = new("joining", "outbox");
    private static readonly PostgresOutbox<ContributionDatabase> Outbox = new(OutboxTable);
    private static readonly StorageTable SeparateOutboxTable = new("separate", "outbox");
    private static readonly PostgresOutbox<SeparateDatabase> SeparateOutbox = new(
        SeparateOutboxTable
    );

    // The registered guards resolve no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddPostgresContributions<ContributionDatabase>()
        .BuildServiceProvider();

    // Each context gets its own options, and so its own save coordinator.
    private static ContributionDatabase Open(
        string connection,
        params IInterceptor[] interceptors
    ) => Open(connection, QueryTrackingBehavior.TrackAll, interceptors);

    private static ContributionDatabase Open(
        string connection,
        QueryTrackingBehavior tracking,
        params IInterceptor[] interceptors
    ) =>
        new(
            new DbContextOptionsBuilder<ContributionDatabase>()
                .UseNpgsql(connection)
                .UseQueryTrackingBehavior(tracking)
                .AddInterceptors(interceptors)
                .ConfigureGloamingCapabilities<ContributionDatabase>(Capabilities)
                .Options
        );

    private static Task<ContributionResult> AddAsync(
        string connection,
        string contributor,
        ContributionValue value,
        QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll
    ) =>
        WriteAsync(
            connection,
            database =>
                new PostgresContributionSets<ContributionDatabase>(database, Outbox).AddAsync(
                    Key,
                    contributor,
                    value,
                    Token
                ),
            tracking
        );

    private static Task<ContributionTimeoutResult> TimeoutAsync(
        string connection,
        DateTimeOffset observed,
        QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll
    ) =>
        WriteAsync(
            connection,
            database =>
                new PostgresContributionSets<ContributionDatabase>(database, Outbox).TimeoutAsync(
                    Key,
                    observed,
                    Token
                ),
            tracking
        );

    private static async Task<T> WriteAsync<T>(
        string connection,
        Func<ContributionDatabase, Task<T>> operation,
        QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll
    )
    {
        await using var database = Open(connection, tracking);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        T result = await operation(database);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return result;
    }

    private static Task<int> SaveAsync(
        ContributionDatabase database,
        bool asynchronous,
        bool accept = true
    ) =>
        asynchronous
            ? database.SaveChangesAsync(accept, Token)
            : Task.FromResult(database.SaveChanges(accept));

    private static async Task ExpectedAsync(
        string connection,
        ContributionSetState state,
        int contributions,
        int outgoing,
        bool timer,
        DueIntentState? timerState = null
    )
    {
        await using var read = Open(connection);
        Assert.Equal(state, (await read.Set<ContributionSetRecord>().SingleAsync(Token)).State);
        Assert.Equal(contributions, await read.Set<ContributionRecord>().CountAsync(Token));
        Assert.Equal(outgoing, await read.Set<OutboxRow>().CountAsync(Token));
        Assert.Equal(timer ? 1 : 0, await read.Set<DueIntentRecord>().CountAsync(Token));
        if (timer)
            Assert.Equal(
                timerState
                    ?? (
                        state == ContributionSetState.Open
                            ? DueIntentState.Pending
                            : DueIntentState.Cancelled
                    ),
                (await read.Set<DueIntentRecord>().SingleAsync(Token)).State
            );
    }

    private static async Task WaitForLockAsync(string connection)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var observer = new NpgsqlConnection(connection);
        await observer.OpenAsync(deadline.Token);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
            observer
        );
        while ((long)(await command.ExecuteScalarAsync(deadline.Token))! == 0)
            await Task.Delay(25, deadline.Token);
    }

    private static readonly ServiceProvider SeparateCapabilities = new ServiceCollection()
        .AddPostgresContributions<SeparateDatabase>()
        .BuildServiceProvider();

    private static SeparateDatabase OpenSeparate(string connection) =>
        new(
            new DbContextOptionsBuilder<SeparateDatabase>()
                .UseNpgsql(connection)
                .ConfigureGloamingCapabilities<SeparateDatabase>(SeparateCapabilities)
                .Options
        );

    private static async Task<T> WriteSeparateAsync<T>(
        string connection,
        Func<SeparateDatabase, Task<T>> operation
    )
    {
        await using var database = OpenSeparate(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        T result = await operation(database);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return result;
    }

    // The same provided tables in another schema of the same database.
    private sealed class SeparateDatabase(DbContextOptions<SeparateDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.MapOutboxRows("separate", "outbox");
            model.ConfigurePostgresDueIntents("separate");
            model.ConfigurePostgresContributions("separate");
        }
    }

    private sealed class ContributionDatabase(DbContextOptions<ContributionDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.MapOutboxRows("joining", "outbox");
            model.ConfigurePostgresDueIntents("joining");
            model.ConfigurePostgresContributions("joining");
            model
                .Entity<ConsumerEffect>()
                .ToTable("consumer_effects", "joining")
                .HasKey(row => row.Id);
        }
    }

    private sealed class ConsumerEffect
    {
        public int Id { get; set; }
        public string Required { get; set; } = null!;
    }

    private sealed class RegisteredDatabase(DbContextOptions<RegisteredDatabase> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.ConfigurePostgresDueIntents("joining");
            model.ConfigurePostgresContributions("joining");
        }
    }

    private sealed class FaultyDatabase(DbContextOptions<FaultyDatabase> options, string fault)
        : DbContext(options)
    {
        internal string Fault => fault;

        protected override void OnModelCreating(ModelBuilder model)
        {
            model.ConfigurePostgresDueIntents("joining");
            model.ConfigurePostgresContributions("joining");
            var set = model.Entity<ContributionSetRecord>();
            var content = model.Entity<ContributionRecord>();
            switch (fault)
            {
                case "set-filter":
                    set.HasQueryFilter("wrong-set", row => row.State == ContributionSetState.Open);
                    break;
                case "content-filter":
                    content.HasQueryFilter("wrong-content", row => row.ContributorId != "hidden");
                    break;
                case "set-key":
                    set.HasKey(row => new
                    {
                        row.ScopeKey,
                        row.GenerationId,
                        row.WorkId,
                    });
                    break;
                case "content-key":
                    content.HasKey(row => new
                    {
                        row.ScopeKey,
                        row.GenerationId,
                        row.WorkId,
                        row.ContributorId,
                    });
                    break;
                case "revision-token":
                    set.Property(row => row.Revision).IsConcurrencyToken(false);
                    break;
                case "completion-type":
                    set.Property(row => row.Completion).HasColumnType("text");
                    break;
                case "roster-type":
                    set.Property(row => row.Expected).HasColumnType("text");
                    break;
                case "deadline-precision":
                    set.Property(row => row.DueAt).HasPrecision(3);
                    break;
                case "content-column":
                    content.Property(row => row.Name).HasColumnName("different");
                    break;
                case "contributor-collation":
                    content.Property(row => row.ContributorId).UseCollation("default");
                    break;
                case "name-length":
                    content.Property(row => row.Name).HasMaxLength(64);
                    break;
                case "set-check-constraint":
                    set.Metadata.RemoveCheckConstraint("ck_contribution_set_revision");
                    break;
                case "foreign-key":
                    content
                        .HasOne<ContributionSetRecord>()
                        .WithMany()
                        .HasForeignKey(row => new
                        {
                            row.ScopeKey,
                            row.WorkId,
                            row.GenerationId,
                        })
                        .HasPrincipalKey(row => new
                        {
                            row.ScopeKey,
                            row.GenerationId,
                            row.WorkId,
                        })
                        .OnDelete(DeleteBehavior.Restrict);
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
        ) => throw new InvalidOperationException("This consumer permits only async native reads.");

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

    private sealed class LoseResponse : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) => throw new IOException("Native completion committed; acknowledgement was lost.");
    }
}
