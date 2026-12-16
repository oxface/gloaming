using System.Globalization;
using System.Reflection;
using Gloaming.Messaging.DueTimeProof;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using DueTimeHost = Gloaming.Messaging.DueTimeProof.Application;

namespace Gloaming.Messaging.DueIntentsPostgres.IntegrationTests;

public sealed partial class DueTimeIntentTests
{
    [Fact]
    public async Task AnEarlyReceiverRetainsTheOccurrenceForACompatibleDueRetry()
    {
        string connection = await SetupAsync();
        await OpenAsync(connection, Guid.NewGuid());
        await ReleaseAsync(connection, Due);
        var message = await DispatchAsync(connection);
        Assert.Contains(
            "DECISION:NotDue",
            await RunAsync(
                connection,
                Host,
                "receive-personnel",
                message.MessageId,
                expectedExit: 12,
                now: Due.AddMinutes(-1)
            ),
            StringComparison.Ordinal
        );
        await using (var read = PersonnelContext(connection))
            Assert.Equal(0, await read.Set<ReminderNotice>().CountAsync(Token));

        Assert.Contains(
            "DECISION:Accepted",
            await RunAsync(connection, Host, "receive-personnel", message.MessageId),
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData("staged", false)]
    [InlineData("saved", false)]
    [InlineData("committed", true)]
    public async Task KilledReleaserRecoversOneOutboxIntentInAnotherProcess(
        string phase,
        bool committed
    )
    {
        string connection = await SetupAsync();
        await OpenAsync(connection, Guid.NewGuid());
        var environment = EnvironmentFor(connection);
        environment["DUE_INTENT_PAUSE"] = phase;
        await using (
            var killed = Start(connection, Host, "release-personnel", environment: environment)
        )
        {
            await killed.WaitForOutputAsync("PAUSED:" + phase, Token);
            await using var read = PersonnelContext(connection);
            Assert.Equal(
                committed ? 1 : 0,
                await read.Set<OutboxMessageRecord>().CountAsync(Token)
            );
            Assert.Equal(
                committed ? IntentState.Released : IntentState.Pending,
                (await read.Set<DueIntent>().SingleAsync(Token)).State
            );
            await killed.KillAsync(Token);
        }

        string recovered = await RunAsync(
            connection,
            Host,
            "release-personnel",
            now: Due.AddDays(30)
        );
        Assert.Contains(committed ? "STAGED:0" : "STAGED:1", recovered, StringComparison.Ordinal);
        await RunAsync(connection, Host, "release-personnel", now: Due.AddDays(60));
        await using var final = PersonnelContext(connection);
        Assert.Equal(1, await final.Set<OutboxMessageRecord>().CountAsync(Token));
        Assert.Equal(IntentState.Released, (await final.Set<DueIntent>().SingleAsync(Token)).State);
        Assert.Equal(Due, (await final.Set<DueIntent>().SingleAsync(Token)).DueAt);
    }

    [Theory]
    [InlineData("saved", false)]
    [InlineData("committed", true)]
    public async Task KilledReceiverRecoversOneNotificationAfterAnUncertainAcceptance(
        string phase,
        bool committed
    )
    {
        string connection = await SetupAsync();
        await OpenAsync(connection, Guid.NewGuid());
        await ReleaseAsync(connection, Due);
        var message = await DispatchAsync(connection);
        var environment = EnvironmentFor(connection);
        environment["DUE_INTENT_PAUSE"] = phase;
        await using (
            var killed = Start(
                connection,
                Host,
                "receive-personnel",
                message.MessageId,
                environment
            )
        )
        {
            await killed.WaitForOutputAsync("PAUSED:" + phase, Token);
            await using var read = PersonnelContext(connection);
            Assert.Equal(committed ? 1 : 0, await read.Set<ReminderNotice>().CountAsync(Token));
            await killed.KillAsync(Token);
        }

        string recovered = await RunAsync(connection, Host, "receive-personnel", message.MessageId);
        Assert.Contains(
            committed ? "DECISION:Duplicate" : "DECISION:Accepted",
            recovered,
            StringComparison.Ordinal
        );
        await using var final = PersonnelContext(connection);
        Assert.Equal(1, await final.Set<ReminderNotice>().CountAsync(Token));
    }

    [Fact]
    public async Task ReleasePreservesAnOpaqueV2PayloadForACompatibleReceiver()
    {
        string connection = await SetupAsync();
        await OpenAsync(connection, Guid.NewGuid(), version: 2);
        Assert.Contains(
            "STAGED:1",
            await RunAsync(connection, Host, "release-personnel"),
            StringComparison.Ordinal
        );
        var message = await DispatchAsync(connection);
        Assert.Equal(2, message.SchemaVersion);
        Assert.Equal("compact", message.Payload.GetProperty("presentation").GetString());
        Assert.Contains(
            "DECISION:Accepted",
            await RunAsync(connection, Host, "receive-personnel", message.MessageId),
            StringComparison.Ordinal
        );
        Assert.Contains(
            "DECISION:Duplicate",
            await RunAsync(connection, Host, "receive-personnel", message.MessageId),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task ConcurrentReleaseProcessesDoNotDuplicateTheOccurrence()
    {
        string connection = await SetupAsync();
        await OpenAsync(connection, Guid.NewGuid());
        var releases = await Task.WhenAll(
            RunAsync(connection, Host, "release-personnel"),
            RunAsync(connection, Host, "release-personnel")
        );
        Assert.Single(releases, value => value.Contains("STAGED:1", StringComparison.Ordinal));
        var message = await DispatchAsync(connection);
        Assert.Contains(
            "DECISION:Accepted",
            await RunAsync(connection, Host, "receive-personnel", message.MessageId),
            StringComparison.Ordinal
        );
        await using var final = PersonnelContext(connection);
        Assert.Equal(1, await final.Set<OutboxMessageRecord>().CountAsync(Token));
        Assert.Equal(1, await final.Set<ReminderNotice>().CountAsync(Token));
    }

    private static Assembly Host => typeof(DueTimeHost).Assembly;

    private static Dictionary<string, string> EnvironmentFor(string connection) =>
        new() { ["DUE_INTENT_CONNECTION"] = connection };

    private static ChildHost Start(
        string connection,
        Assembly binary,
        string role,
        Guid? messageId = null,
        Dictionary<string, string>? environment = null,
        DateTimeOffset? now = null
    )
    {
        var arguments = new List<string>
        {
            role,
            Scope,
            (now ?? Due).ToString("O", CultureInfo.InvariantCulture),
        };
        if (messageId is { } id)
            arguments.Add(id.ToString("D"));

        return new ChildHost(
            binary,
            environment ?? EnvironmentFor(connection),
            arguments.ToArray()
        );
    }

    private static async Task<string> RunAsync(
        string connection,
        Assembly binary,
        string role,
        Guid? messageId = null,
        int expectedExit = 0,
        DateTimeOffset? now = null
    )
    {
        await using var child = Start(connection, binary, role, messageId, now: now);
        Assert.Equal(expectedExit, await child.WaitForExitAsync(Token));
        return child.Output;
    }
}
