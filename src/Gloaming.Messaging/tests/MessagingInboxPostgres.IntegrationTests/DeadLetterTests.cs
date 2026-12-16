using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Transactions;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.IntegrationTests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class DeadLetterTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task ContinuationsStayOnTheirTableWhenLaneFilterAndPositionsMatch()
    {
        string connection = await DatabaseAsync(postgres);
        await using var provider = DeadLetterProvider(connection);
        for (int i = 0; i < 3; i++)
            await RetainFailureAsync(provider, Message());

        // Identical rows in the same-named table of another schema and another table of the
        // same schema: only table identity distinguishes their continuations.
        await SqlAsync(
            connection,
            """
            CREATE SCHEMA archive;
            CREATE TABLE archive.inbox (LIKE receiver.inbox INCLUDING ALL);
            INSERT INTO archive.inbox SELECT * FROM receiver.inbox;
            CREATE TABLE receiver.inbox_archive (LIKE receiver.inbox INCLUDING ALL);
            INSERT INTO receiver.inbox_archive SELECT * FROM receiver.inbox;
            """
        );
        var services = new ServiceCollection();
        services.AddDbContext<ArchiveSchemaInbox>(options => options.UseNpgsql(connection));
        services.AddDbContext<ArchiveTableInbox>(options => options.UseNpgsql(connection));
        services.AddPostgresInboxDeadLetters<ArchiveSchemaInbox>(ArchiveSchemaInbox.Table);
        services.AddPostgresInboxDeadLetters<ArchiveTableInbox>(ArchiveTableInbox.Table);
        await using var archives = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var scope = provider.CreateAsyncScope();
        await using var archiveScope = archives.CreateAsyncScope();
        Func<InboxDeadLetterQuery, Task<InboxDeadLetterPage>>[] tables =
        [
            List<InboxConsumer>(scope.ServiceProvider),
            List<ArchiveSchemaInbox>(archiveScope.ServiceProvider),
            List<ArchiveTableInbox>(archiveScope.ServiceProvider),
        ];
        var firsts = new List<InboxDeadLetterPage>();
        foreach (var list in tables)
        {
            var first = await list(new(2, "review"));
            var rest = await list(new(2, "review", first.NextCursor));
            var all = await list(new(3, "review"));
            Assert.Equal(all.Items, first.Items.Concat(rest.Items));
            Assert.Null(rest.NextCursor);
            Assert.Null(all.NextCursor);
            firsts.Add(first);
        }

        Assert.All(firsts, page => Assert.Equal(firsts[0].Items, page.Items));
        for (int issued = 0; issued < tables.Length; issued++)
        for (int presented = 0; presented < tables.Length; presented++)
            if (issued != presented)
                await Assert.ThrowsAsync<ArgumentException>(() =>
                    tables[presented](new(2, "review", firsts[issued].NextCursor))
                );
    }

    [Fact]
    public async Task PagesUseDatabaseUuidOrderAtTiedTimesAndFilterExactLaneAndCode()
    {
        string connection = await DatabaseAsync(postgres);
        await using var provider = DeadLetterProvider(connection);
        Guid[] ids =
        [
            Guid.Parse("ffffffff-0000-0000-0000-000000000001"),
            Guid.Parse("00000001-0000-0000-0000-000000000001"),
            Guid.Parse("10000000-0000-0000-0000-000000000001"),
            Guid.Parse("000000ff-0000-0000-0000-000000000001"),
            Guid.Parse("80000000-0000-0000-0000-000000000001"),
        ];
        foreach (Guid id in ids)
            await RetainFailureAsync(provider, Message(id));

        await RetainFailureAsync(provider, Message(producer: "other"));
        await RetainFailureAsync(provider, Message(), "render.other");
        provider.GetRequiredService<FailureRecoveryTests.FailureScenario>().Decide =
            _ => new InboxFailureDecision.DeadLetter("Review");
        await RetainFailureAsync(provider, Message());
        await SqlAsync(
            connection,
            "UPDATE receiver.inbox SET dead_lettered_at = '2026-10-01T00:00:00Z'"
        );
        await using var scope = provider.CreateAsyncScope();
        var letters = scope.ServiceProvider.InboxDeadLetters<InboxConsumer>();
        var first = await letters.ListAsync("render", "exports", new(2, "review"), Token);
        Assert.Equal(
            ids.OrderBy(id => id.ToString("D"), StringComparer.Ordinal).Take(2),
            first.Items.Select(item => item.MessageId)
        );
        Assert.NotNull(first.NextCursor);
        var second = await letters.ListAsync(
            "render",
            "exports",
            new(2, "review", first.NextCursor),
            Token
        );
        var third = await letters.ListAsync(
            "render",
            "exports",
            new(2, "review", second.NextCursor),
            Token
        );
        Assert.Single(third.Items);
        Assert.Null(third.NextCursor);
        var all = first.Items.Concat(second.Items).Concat(third.Items).ToArray();
        Assert.Equal(
            ids.OrderBy(id => id.ToString("D"), StringComparer.Ordinal),
            all.Select(item => item.MessageId)
        );
        Assert.Equal(5, all.Select(item => item.MessageId).Distinct().Count());
        Assert.All(all, item => Assert.Equal("review", item.LastFailureCode));
        Assert.Single(
            (await letters.ListAsync("render", "exports", new(50, "Review"), Token)).Items
        );
        Assert.Empty((await letters.ListAsync("Render", "exports", new(), Token)).Items);
        Assert.Empty(
            (await letters.ListAsync("render", "exports", new(50, "missing"), Token)).Items
        );
        Assert.Single((await letters.ListAsync("render.other", "exports", new(), Token)).Items);
        Assert.Single((await letters.ListAsync("render", "other", new(), Token)).Items);
        Assert.Empty(
            scope.ServiceProvider.GetRequiredService<InboxConsumer>().ChangeTracker.Entries()
        );

        // A position can change page size but cannot be reused for another lane/filter.
        Assert.Equal(
            3,
            (
                await letters.ListAsync(
                    "render",
                    "exports",
                    new(100, "review", first.NextCursor),
                    Token
                )
            )
                .Items
                .Count
        );
        const string unavailable =
            "Host=127.0.0.1;Port=1;Database=absent;Username=unused;Timeout=1";
        await using var offline = DeadLetterProvider(unavailable);
        await using var offlineScope = offline.CreateAsyncScope();
        var offlineLetters = offlineScope.ServiceProvider.GetRequiredService<
            IInboxDeadLetters<InboxConsumer>
        >();
        var untouchable = new UntouchableTransaction();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            offlineLetters.ListAsync(
                untouchable,
                "other",
                "exports",
                new(2, "review", first.NextCursor),
                Token
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            offlineLetters.ListAsync(
                untouchable,
                "render",
                "other",
                new(2, "review", first.NextCursor),
                Token
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            offlineLetters.ListAsync(
                untouchable,
                "render",
                "exports",
                new(2, "Review", first.NextCursor),
                Token
            )
        );
    }

    [Fact]
    public async Task InspectionSelectsDetachedMetadataAndExcludesOtherLifecycleStates()
    {
        string connection = await DatabaseAsync(postgres);
        using var capture = new ReadCapture(connection);
        await using var provider = DeadLetterProvider(connection);
        var original = Message(json: "{\"private-payload\":\"must-not-be-selected\"}");
        await RetainFailureAsync(provider, original);
        var pending = Message();
        await ReceiveAsync(provider, pending);
        await using (var success = Provider(connection))
            Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(success));
        var waiting = Message();
        await ReceiveAsync(provider, waiting);

        capture.Commands.Clear();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<InboxConsumer>();
        var letters = scope.ServiceProvider.InboxDeadLetters<InboxConsumer>();
        var item = Assert.IsType<InboxDeadLetter>(
            await letters.GetAsync("render", "exports", original.MessageId, Token)
        );
        Assert.Equal(original.MessageId, item.MessageId);
        Assert.Equal(original.MessageName, item.MessageName);
        Assert.Equal(original.SchemaVersion, item.SchemaVersion);
        Assert.Equal(1, item.Revision);
        Assert.Equal(1, item.FailureCount);
        Assert.Equal(0, item.RedriveCount);
        Assert.Single((await letters.ListAsync("render", "exports", new(), Token)).Items);
        Assert.Null(await letters.GetAsync("render", "exports", pending.MessageId, Token));
        Assert.Null(await letters.GetAsync("render", "exports", waiting.MessageId, Token));
        Assert.Null(await letters.GetAsync("other", "exports", original.MessageId, Token));
        Assert.Null(await letters.GetAsync("render", "other", original.MessageId, Token));
        Assert.Null(await letters.GetAsync("render", "exports", Guid.NewGuid(), Token));
        Assert.Empty(database.ChangeTracker.Entries());
        Assert.Null(database.Database.CurrentTransaction);
        Assert.NotEmpty(capture.Commands);
        foreach (string sql in capture.Commands.ToArray())
        {
            Assert.DoesNotContain("payload", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("tenant_key", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("FOR UPDATE", sql, StringComparison.Ordinal);
        }

        string json = JsonSerializer.Serialize(item);
        Assert.DoesNotContain("payload", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TenantKey", json, StringComparison.Ordinal);
        Assert.DoesNotContain("CorrelationId", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", json, StringComparison.Ordinal);
        Assert.Equal(
            InboxRetryResult.Retried,
            await letters.RetryAsync(
                "render",
                "exports",
                original.MessageId,
                item.ReceiptId,
                item.Revision,
                Token
            )
        );
        Assert.Null(await letters.GetAsync("render", "exports", original.MessageId, Token));
        Assert.Empty((await letters.ListAsync("render", "exports", new(), Token)).Items);
    }

    [Theory]
    [InlineData(0, null, null)]
    [InlineData(101, null, null)]
    [InlineData(-1, null, null)]
    [InlineData(1, "", null)]
    [InlineData(1, " ", null)]
    [InlineData(1, null, "")]
    [InlineData(1, null, "not-a-cursor!")]
    [InlineData(1, null, "bnVsbA")]
    [InlineData(1, null, "e30")]
    public async Task InvalidQueriesRejectBeforeUsingTheTransaction(
        int size,
        string? code,
        string? after
    )
    {
        await using var provider = DeadLetterProvider(
            "Host=127.0.0.1;Port=1;Database=absent;Username=unused;Timeout=1"
        );
        await using var scope = provider.CreateAsyncScope();
        var letters = scope.ServiceProvider.GetRequiredService<IInboxDeadLetters<InboxConsumer>>();
        var transaction = new UntouchableTransaction();
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            letters.ListAsync(transaction, "render", "exports", new(size, code, after), Token)
        );
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            letters.ListAsync(transaction, "render", "exports", new(1, new string('x', 129)), Token)
        );
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            letters.ListAsync(
                transaction,
                "render",
                "exports",
                new(1, After: new string('x', 1025)),
                Token
            )
        );
    }

    [Fact]
    public async Task ReadsRejectAnAmbientTransactionAndObserveCancellation()
    {
        string connection = await DatabaseAsync(postgres);
        await using var provider = DeadLetterProvider(connection);
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<InboxConsumer>();
        var letters = scope.ServiceProvider.GetRequiredService<IInboxDeadLetters<InboxConsumer>>();
        await using var owned = await database.Database.BeginTransactionAsync(Token);
        var transaction = owned.GetDbTransaction();
        using (var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                letters.ListAsync(transaction, "render", "exports", new(), Token)
            );
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                letters.GetAsync(transaction, "render", "exports", Guid.NewGuid(), Token)
            );
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            letters.ListAsync(transaction, "render", "exports", new(), cancelled.Token)
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            letters.GetAsync(transaction, "render", "exports", Guid.NewGuid(), cancelled.Token)
        );
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            letters.ListAsync(transaction, " ", "exports", new(), Token)
        );
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            letters.GetAsync(transaction, "render", "exports", Guid.Empty, Token)
        );
    }

    [Fact]
    public async Task LiveInspectionDoesNotWaitForRetryAndAnObservedRevisionCanBecomeStale()
    {
        string connection = await DatabaseAsync(postgres);
        await using var provider = DeadLetterProvider(connection);
        var message = Message();
        await RetainFailureAsync(provider, message);
        await using var scope = provider.CreateAsyncScope();
        var letters = scope.ServiceProvider.InboxDeadLetters<InboxConsumer>();
        var before = (await letters.GetAsync("render", "exports", message.MessageId, Token))!;
        await using (var owner = Context(connection))
        await using (var transaction = await owner.Database.BeginTransactionAsync(Token))
        {
            await owner.Database.ExecuteSqlRawAsync(
                """
                UPDATE receiver.inbox SET dead_lettered_at = NULL, revision = revision + 1,
                    failures_since_redrive = 0, redrive_count = redrive_count + 1,
                    last_redriven_at = clock_timestamp()
                """,
                Token
            );
            Assert.Equal(
                before,
                await letters
                    .GetAsync("render", "exports", message.MessageId, Token)
                    .WaitAsync(TimeSpan.FromSeconds(5), Token)
            );
            Assert.Single(
                (
                    await letters
                        .ListAsync("render", "exports", new(), Token)
                        .WaitAsync(TimeSpan.FromSeconds(5), Token)
                ).Items
            );
            await transaction.CommitAsync(Token);
        }

        Assert.Null(await letters.GetAsync("render", "exports", message.MessageId, Token));
        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(provider));
        var again = (await letters.GetAsync("render", "exports", message.MessageId, Token))!;
        Assert.Equal(before.FailureCount + 1, again.FailureCount);
        Assert.Equal(before.Revision + 2, again.Revision);
        Assert.Equal(1, again.FailuresSinceRedrive);
        Assert.Equal(1, again.RedriveCount);
        Assert.NotNull(again.LastRedrivenAt);
        Assert.Equal(before.ReceivedAt, again.ReceivedAt);
        Assert.True(again.DeadLetteredAt >= before.DeadLetteredAt);
        Assert.Equal(
            InboxRetryResult.NotApplied,
            await letters.RetryAsync(
                "render",
                "exports",
                message.MessageId,
                before.ReceiptId,
                before.Revision,
                Token
            )
        );
        Assert.Equal(again, await letters.GetAsync("render", "exports", message.MessageId, Token));
        Assert.Equal(
            InboxRetryResult.Retried,
            await letters.RetryAsync(
                "render",
                "exports",
                message.MessageId,
                again.ReceiptId,
                again.Revision,
                Token
            )
        );
    }

    [Fact]
    public async Task ContinuationToleratesDisappearingRowsAndFreshProvidersAfterRetry()
    {
        string connection = await DatabaseAsync(postgres);
        await using var provider = DeadLetterProvider(connection);
        for (int i = 0; i < 4; i++)
            await RetainFailureAsync(provider, Message());

        await using var scope = provider.CreateAsyncScope();
        var letters = scope.ServiceProvider.InboxDeadLetters<InboxConsumer>();
        var page = await letters.ListAsync("render", "exports", new(2), Token);
        Assert.NotNull(page.NextCursor);
        foreach (var item in (await letters.ListAsync("render", "exports", new(), Token)).Items)
            Assert.Equal(
                InboxRetryResult.Retried,
                await letters.RetryAsync(
                    "render",
                    "exports",
                    item.MessageId,
                    item.ReceiptId,
                    item.Revision,
                    Token
                )
            );

        await using var restarted = DeadLetterProvider(connection);
        await using var fresh = restarted.CreateAsyncScope();
        var continued = await fresh
            .ServiceProvider.InboxDeadLetters<InboxConsumer>()
            .ListAsync("render", "exports", new(2, After: page.NextCursor), Token);
        Assert.Empty(continued.Items);
        Assert.Null(continued.NextCursor);
        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(restarted));
        Assert.Single((await letters.ListAsync("render", "exports", new(), Token)).Items);
    }

    private static ServiceProvider DeadLetterProvider(string connection)
    {
        var services = Services(
            connection,
            new HandlerScenario
            {
                OnHandle = (_, _, _) => throw new IOException("processing failed"),
            }
        );
        services.AddSingleton(
            new FailureRecoveryTests.FailureScenario
            {
                Decide = _ => new InboxFailureDecision.DeadLetter("review"),
            }
        );
        services.AddInboxFailurePolicy<InboxConsumer, FailureRecoveryTests.Policy>("render");
        services.AddInboxHandler<InboxConsumer, LocalHandler>("render.other");
        services.AddInboxFailurePolicy<InboxConsumer, FailureRecoveryTests.Policy>("render.other");
        services.AddPostgresInboxDeadLetters<InboxConsumer>(Inbox);

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private static async Task RetainFailureAsync(
        ServiceProvider provider,
        IncomingMessage message,
        string subscription = "render"
    )
    {
        await ReceiveAsync(provider, message, subscription);
        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await ProcessAsync(provider, subscription: subscription)
        );
    }

    private static Func<InboxDeadLetterQuery, Task<InboxDeadLetterPage>> List<TDbContext>(
        IServiceProvider services
    )
        where TDbContext : DbContext
    {
        var letters = services.InboxDeadLetters<TDbContext>();
        return query => letters.ListAsync("render", "exports", query, Token);
    }

    // Empty contexts as store keys: each names its own registration of a copied inbox table.
    public sealed class ArchiveSchemaInbox(DbContextOptions<ArchiveSchemaInbox> options)
        : DbContext(options)
    {
        internal static StorageTable Table { get; } = new("archive", "inbox");
    }

    public sealed class ArchiveTableInbox(DbContextOptions<ArchiveTableInbox> options)
        : DbContext(options)
    {
        internal static StorageTable Table { get; } = new("receiver", "inbox_archive");
    }

    // Records the statements Npgsql sends to one proof database. Storage commands run on the
    // caller's ADO.NET transaction, so EF command interceptors never see them.
    private sealed class ReadCapture : IDisposable
    {
        private readonly ActivityListener listener;

        internal ReadCapture(string connection)
        {
            string database = new NpgsqlConnectionStringBuilder(connection).Database!;
            listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                    ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (
                        activity.GetTagItem("db.namespace") as string == database
                        && (
                            activity.GetTagItem("db.query.text")
                            ?? activity.GetTagItem("db.statement")
                        )
                            is string text
                    )
                        Commands.Enqueue(text);
                },
            };
            ActivitySource.AddActivityListener(listener);
        }

        internal ConcurrentQueue<string> Commands { get; } = new();

        public void Dispose() => listener.Dispose();
    }
}
