using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Transactions;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.Tests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.Tests;

public sealed class DeadLetterTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task InboxDeadLetterPageContinuation_FromAnotherTableWithIdenticalRows_IsRejected()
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
        Func<DeadLetterQuery, Task<DeadLetterPage<InboxDeadLetter>>>[] tables =
        [
            List<InboxConsumer>(scope.ServiceProvider),
            List<ArchiveSchemaInbox>(archiveScope.ServiceProvider),
            List<ArchiveTableInbox>(archiveScope.ServiceProvider),
        ];
        var firsts = new List<DeadLetterPage<InboxDeadLetter>>();
        foreach (var list in tables)
        {
            var first = await list(new() { PageSize = 2, FailureCode = "review" });
            var rest = await list(
                new()
                {
                    PageSize = 2,
                    FailureCode = "review",
                    After = first.NextCursor,
                }
            );
            var all = await list(new() { PageSize = 3, FailureCode = "review" });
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
                    tables[presented]
                        (
                            new()
                            {
                                PageSize = 2,
                                FailureCode = "review",
                                After = firsts[issued].NextCursor,
                            }
                        )
                );
    }

    [Fact]
    public async Task InboxDeadLetterInspection_BesideOtherStatesAndLanes_ReturnsOnlyDeadLettersAsMetadata()
    {
        string connection = await DatabaseAsync(postgres);
        await using var provider = DeadLetterProvider(connection);
        var original = Message(json: "{\"private-payload\":\"must-not-be-selected\"}");
        await RetainFailureAsync(provider, original);
        var pending = Message();
        await ReceiveAsync(provider, pending);
        await using (var success = Provider(connection))
            Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(success));
        var waiting = Message();
        await ReceiveAsync(provider, waiting);

        using var capture = new PostgresStatements(connection);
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
        Assert.NotEmpty(capture.All);
        foreach (string sql in capture.All.ToArray())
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
            DeadLetterRedriveResult.Redriven,
            await letters.RedriveAsync(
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

    // The store forwards each query to DeadLetterPageRequest.Admit, whose rules
    // Messaging.Tests' DeadLetterPageRequestTests prove; this shows the store admits before it
    // touches the caller's transaction or the database.
    [Fact]
    public async Task InboxDeadLetterQuery_WithAnInvalidPageSize_IsRejectedBeforeUsingTheTransaction()
    {
        await using var provider = DeadLetterProvider(
            "Host=127.0.0.1;Port=1;Database=absent;Username=unused;Timeout=1"
        );
        await using var scope = provider.CreateAsyncScope();
        var letters = scope.ServiceProvider.GetRequiredService<IInboxDeadLetters<InboxConsumer>>();
        var rejection = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            letters.ListAsync(
                new UntouchableTransaction(),
                "render",
                "exports",
                new() { PageSize = 0 },
                Token
            )
        );
        Assert.Equal("pageSize", rejection.ParamName);
    }

    [Fact]
    public async Task InboxDeadLetterRead_WithACancelledToken_IsCancelled()
    {
        string connection = await DatabaseAsync(postgres);
        await using var provider = DeadLetterProvider(connection);
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<InboxConsumer>();
        var letters = scope.ServiceProvider.GetRequiredService<IInboxDeadLetters<InboxConsumer>>();
        await using var owned = await database.Database.BeginTransactionAsync(Token);
        var transaction = owned.GetDbTransaction();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            letters.ListAsync(transaction, "render", "exports", new(), cancelled.Token)
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            letters.GetAsync(transaction, "render", "exports", Guid.NewGuid(), cancelled.Token)
        );
    }

    [Fact]
    public async Task InboxDeadLetterCall_WithAnInvalidArgument_IsRejectedBeforeUsingTheTransaction()
    {
        var letters = new PostgresInboxDeadLetters<InboxConsumer>(Inbox);
        var transaction = new UntouchableTransaction();
        var id = Guid.NewGuid();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("messageId", () =>
            letters.GetAsync(transaction, "render", "exports", Guid.Empty, Token)
        );
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("messageId", () =>
            letters.RedriveAsync(transaction, "render", "exports", Guid.Empty, id, 0, Token)
        );
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("expectedReceiptId", () =>
            letters.RedriveAsync(transaction, "render", "exports", id, Guid.Empty, 0, Token)
        );
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("expectedRevision", () =>
            letters.RedriveAsync(transaction, "render", "exports", id, id, -1, Token)
        );
    }

    [Fact]
    public async Task InboxDeadLetterInspection_BesideAnUncommittedRedrive_DoesNotWaitAndCanGoStale()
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
                    .WaitAsync(Limits.WithoutWaiting, Token)
            );
            Assert.Single(
                (
                    await letters
                        .ListAsync("render", "exports", new(), Token)
                        .WaitAsync(Limits.WithoutWaiting, Token)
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
            DeadLetterRedriveResult.NotApplied,
            await letters.RedriveAsync(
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
            DeadLetterRedriveResult.Redriven,
            await letters.RedriveAsync(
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
    public async Task InboxDeadLetterPageContinuation_AfterItsRowsAreRedriven_ReturnsAnEmptyPageOnAFreshProvider()
    {
        string connection = await DatabaseAsync(postgres);
        await using var provider = DeadLetterProvider(connection);
        for (int i = 0; i < 4; i++)
            await RetainFailureAsync(provider, Message());

        await using var scope = provider.CreateAsyncScope();
        var letters = scope.ServiceProvider.InboxDeadLetters<InboxConsumer>();
        var page = await letters.ListAsync("render", "exports", new() { PageSize = 2 }, Token);
        Assert.NotNull(page.NextCursor);
        foreach (var item in (await letters.ListAsync("render", "exports", new(), Token)).Items)
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await letters.RedriveAsync(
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
            .ListAsync("render", "exports", new() { PageSize = 2, After = page.NextCursor }, Token);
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
            new FailureScenario { Decide = _ => new FailureDecision.DeadLetter("review") }
        );
        services.AddInboxFailurePolicy<InboxConsumer, ScenarioPolicy>();
        services.AddInboxHandler<InboxConsumer, LocalHandler>("render.other");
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

    private static Func<DeadLetterQuery, Task<DeadLetterPage<InboxDeadLetter>>> List<TContext>(
        IServiceProvider services
    )
        where TContext : DbContext
    {
        var letters = services.InboxDeadLetters<TContext>();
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
}
