using System.Collections.Concurrent;
using System.Text.Json;
using Gloaming.Messaging.DueTimeProof;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Messaging.DueIntentsPostgres.IntegrationTests;

// Every assertion names a PostgresDueIntents result or a stored occurrence or outbox row. How a
// receiver judges a delivered occurrence (generation, due time, relevance) is consumer policy;
// docs/due-intents.md shows the shape.
public sealed partial class DueTimeIntentTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Due = new(2030, 3, 15, 9, 0, 0, TimeSpan.Zero);
    private const string Scope = "admitted-organization";
    private static readonly int[] EnvelopeItems = [1, 2];

    [Fact]
    public async Task ReleasePreservesTheCompleteSelectedWireEnvelopeThroughNativeDispatch()
    {
        string connection = await SetupAsync();
        Guid delivery = Guid.NewGuid();
        var message = new OutgoingMessage(
            delivery,
            "selected-route",
            "selected.wire-name",
            3,
            JsonSerializer.SerializeToElement(new { title = "résumé", items = EnvelopeItems }),
            Scope,
            "selected-conversation",
            "selected-cause",
            "00-11111111111111111111111111111111-2222222222222222-01",
            "vendor=value"
        );
        await WriteAsync(connection, database =>
        {
            NativeDueIntents.Stage(database, Scope, Guid.NewGuid(), Guid.NewGuid(), Due, message);
            return Task.FromResult(true);
        });
        Assert.Equal(delivery, Assert.Single(await ReleaseAsync(connection, Due)));
        var published = await DispatchAsync(connection);
        Assert.Equal(delivery, published.MessageId);
        Assert.Equal("selected-route", published.RouteKey);
        Assert.Equal("selected.wire-name", published.MessageName);
        Assert.Equal(3, published.SchemaVersion);
        Assert.Equal(Scope, published.TenantKey);
        Assert.Equal("selected-conversation", published.CorrelationId);
        Assert.Equal("selected-cause", published.CausationId);
        Assert.Equal(
            "00-11111111111111111111111111111111-2222222222222222-01",
            published.TraceParent
        );
        Assert.Equal("vendor=value", published.TraceState);
        Assert.True(JsonElement.DeepEquals(message.Payload, published.Payload));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RolledBackBusinessCreationLeavesNoDueIntentOrOutbox(bool save)
    {
        string connection = await SetupAsync();
        await using (var database = PersonnelContext(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Personnel.Open(database, Scope, Guid.NewGuid(), "assigned-hr", Due);
            if (save)
                await database.SaveChangesAsync(Token);

            await transaction.RollbackAsync(Token);
        }

        await using var read = PersonnelContext(connection);
        Assert.Equal(0, await read.Set<ProbationCase>().CountAsync(Token));
        Assert.Equal(0, await read.Set<DueIntent>().CountAsync(Token));
        Assert.Equal(0, await read.Set<OutboxRow>().CountAsync(Token));
    }

    [Fact]
    public async Task ReleaseSelectsAnOccurrenceOnlyFromItsDueInstantAndOnce()
    {
        string connection = await SetupAsync();
        await OpenAsync(connection, Guid.NewGuid());
        Assert.Empty(await ReleaseAsync(connection, Due.AddTicks(-10)));
        Assert.Single(await ReleaseAsync(connection, Due));
        Assert.Empty(await ReleaseAsync(connection, Due.AddYears(1)));
        await using var read = PersonnelContext(connection);
        Assert.Equal(IntentState.Released, (await read.Set<DueIntent>().SingleAsync(Token)).State);
        Assert.Equal(1, await read.Set<OutboxRow>().CountAsync(Token));
    }

    [Fact]
    public async Task LateRecoveryReleasesBoundedPersistedWorkOnceWithoutPlanningRecurrences()
    {
        string connection = await SetupAsync();
        for (int index = 0; index < 3; index++)
            await OpenAsync(connection, Guid.NewGuid(), due: Due.AddDays(index));

        Assert.Equal(2, (await ReleaseAsync(connection, Due.AddYears(1), maximum: 2)).Length);
        Assert.Single(await ReleaseAsync(connection, Due.AddYears(1), maximum: 2));
        Assert.Empty(await ReleaseAsync(connection, Due.AddYears(2), maximum: 2));
        await using var read = PersonnelContext(connection);
        Assert.Equal(3, await read.Set<DueIntent>().CountAsync(Token));
        Assert.Equal(3, await read.Set<OutboxRow>().CountAsync(Token));
    }

    [Fact]
    public async Task AFailedReleaseSaveRollsBackBothTheTransitionAndItsOutbox()
    {
        string connection = await SetupAsync();
        await OpenAsync(connection, Guid.NewGuid());
        await using (var database = PersonnelContext(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await NativeDueIntents.ReleaseAsync(database, Scope, Due, 1, Token);
            database.Add(new ProbationCase { ScopeKey = Scope, Id = Guid.NewGuid() });
            await Assert.ThrowsAsync<DbUpdateException>(() => database.SaveChangesAsync(Token));
        }

        await using var read = PersonnelContext(connection);
        Assert.Equal(IntentState.Pending, (await read.Set<DueIntent>().SingleAsync(Token)).State);
        Assert.Equal(0, await read.Set<OutboxRow>().CountAsync(Token));
        Assert.Single(await ReleaseAsync(connection, Due));
    }

    [Fact]
    public async Task ExtensionAndReassignmentSuppressTheOldOccurrenceAndReleaseOnlyTheNewOne()
    {
        string connection = await SetupAsync();
        Guid id = Guid.NewGuid();
        await OpenAsync(connection, id);
        var replacement = await WriteAsync(connection, database =>
            Personnel.ReplaceAsync(database, Scope, id, "new-hr", Due.AddDays(7), Token)
        );
        Assert.Equal(Suppression.Suppressed, replacement.Previous);
        Assert.Empty(await ReleaseAsync(connection, Due));
        Assert.Single(await ReleaseAsync(connection, Due.AddDays(7)));
        Assert.Equal(replacement.Occurrence, OccurrenceOf(await DispatchAsync(connection)));
        await using var read = PersonnelContext(connection);
        var intents = await read.Set<DueIntent>().ToArrayAsync(Token);
        Assert.Equal(2, intents.Length);
        Assert.Single(intents, row => row.State == IntentState.Cancelled);
        Assert.Single(intents, row => row.State == IntentState.Released);
    }

    [Fact]
    public async Task CompletionAfterReleaseReportsAnAlreadyReleasedOccurrence()
    {
        string connection = await SetupAsync();
        Guid id = Guid.NewGuid();
        await OpenAsync(connection, id);
        await ReleaseAsync(connection, Due);
        Assert.Equal(
            Suppression.AlreadyReleased,
            await WriteAsync(connection, database =>
                Personnel.FinishAsync(database, Scope, id, CaseStatus.Completed, Token)
            )
        );
        await using var read = PersonnelContext(connection);
        Assert.Equal(IntentState.Released, (await read.Set<DueIntent>().SingleAsync(Token)).State);
        Assert.Equal(1, await read.Set<OutboxRow>().CountAsync(Token));
    }

    [Fact]
    public async Task ScopeAndModuleIdentityDoNotShareSelection()
    {
        string connection = await SetupAsync();
        Guid id = Guid.NewGuid();
        await OpenAsync(connection, id, scope: "Tenant");
        await OpenAsync(connection, id, scope: "tenant");
        await using (var database = GrowthContext(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await Growth.ApprovedClosureAsync(database, "Tenant", id, Due.AddYears(-1), Due, Token);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        Assert.Single(await ReleaseAsync(connection, Due, scope: "Tenant"));
        Assert.Equal("Tenant", (await DispatchAsync(connection)).TenantKey);
        await using var personnel = PersonnelContext(connection);
        var pending = await personnel
            .Set<DueIntent>()
            .SingleAsync(row => row.State == IntentState.Pending, Token);
        Assert.Equal("tenant", pending.ScopeKey);
        await using var growth = GrowthContext(connection);
        Assert.Equal(IntentState.Pending, (await growth.Set<DueIntent>().SingleAsync(Token)).State);
        Assert.Equal(0, await growth.Set<OutboxRow>().CountAsync(Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public async Task UnboundedOrEmptyBatchRequestsAreRejected(int maximum)
    {
        string connection = await SetupAsync();
        var rejection = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            ReleaseAsync(connection, Due, maximum)
        );
        Assert.Equal("maximum", rejection.ParamName);
    }

    [Fact]
    public async Task NativeClockPrecisionAndTransactionRequirementsAreExplicit()
    {
        string connection = await SetupAsync();
        await using var database = PersonnelContext(connection);
        var untransacted = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeDueIntents.ReleaseAsync(database, Scope, Due, 1, Token)
        );
        Assert.Equal(
            "Use the original active native ReadCommitted transaction, with no ambient or enlisted transaction, for due-intent operations.",
            untransacted.Message
        );
        foreach (var imprecise in new[] { Due.AddTicks(1), Due.ToOffset(TimeSpan.FromHours(2)) })
            Assert.Equal(
                "Use an explicit UTC instant at PostgreSQL microsecond precision.",
                (
                    await Assert.ThrowsAsync<ArgumentException>(() =>
                        ReleaseAsync(connection, imprecise)
                    )
                ).Message
            );
    }

    private async Task<string> SetupAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var personnel = PersonnelContext(connection);
        await personnel.Database.EnsureCreatedAsync(Token);
        await personnel.CreateOutboxAsync(NativeDueIntents.OutboxTable("personnel_proof"), Token);
        await using var growth = GrowthContext(connection);
        await growth.Database.ExecuteSqlRawAsync(growth.Database.GenerateCreateScript(), Token);
        await growth.CreateOutboxAsync(NativeDueIntents.OutboxTable("growth_proof"), Token);
        return connection;
    }

    private static PersonnelDatabase PersonnelContext(string connection) =>
        new(NativeDatabase.Options<PersonnelDatabase>(connection));

    private static GrowthDatabase GrowthContext(string connection) =>
        new(NativeDatabase.Options<GrowthDatabase>(connection));

    private static async Task<T> WriteAsync<T>(
        string connection,
        Func<PersonnelDatabase, Task<T>> action
    )
    {
        await using var database = PersonnelContext(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        T result = await action(database);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return result;
    }

    private static Task<Guid> OpenAsync(
        string connection,
        Guid id,
        string scope = Scope,
        DateTimeOffset? due = null
    ) =>
        WriteAsync(connection, database =>
            Task.FromResult(Personnel.Open(database, scope, id, "assigned-hr", due ?? Due))
        );

    private static Task<Guid[]> ReleaseAsync(
        string connection,
        DateTimeOffset now,
        int maximum = 1,
        string scope = Scope
    ) =>
        WriteAsync(connection, database =>
            NativeDueIntents.ReleaseAsync(database, scope, now, maximum, Token)
        );

    // The occurrence generation the fixture staged in the released envelope's payload.
    private static Guid OccurrenceOf(OutgoingMessage message) =>
        message.Payload.GetProperty("occurrenceId").GetGuid();

    private static async Task<OutgoingMessage> DispatchAsync(string connection)
    {
        await using var database = PersonnelContext(connection);
        var publisher = new RecordingPublisher();
        var services = new ServiceCollection().AddSingleton(database).AddSingleton(publisher);
        services.AddPostgresOutboxDispatcher<PersonnelDatabase, RecordingPublisher>(
            NativeDueIntents.OutboxTable("personnel_proof"),
            new(TimeSpan.FromSeconds(30), TimeSpan.Zero)
        );
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(
            OutboxDispatchResult.Published,
            await provider.DispatchNextAsync<PersonnelDatabase>(Token)
        );
        return Assert.Single(publisher.Messages);
    }

    private sealed class RecordingPublisher : IMessagePublisher
    {
        public ConcurrentQueue<OutgoingMessage> Messages { get; } = new();

        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            Messages.Enqueue(message);
            return Task.CompletedTask;
        }
    }

    private static async Task WaitForBlockedAsync(string connection)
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
}
