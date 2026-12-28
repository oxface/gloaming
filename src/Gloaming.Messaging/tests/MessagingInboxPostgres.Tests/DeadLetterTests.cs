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
}
