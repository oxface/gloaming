using System.Text.Json;
using AgentPersistenceDemo;
using Gloaming.Agents.EntityFrameworkCore;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;

namespace RetainedHistoryConsumer;

public static class RetainedHistoryJourney
{
    public static async Task RunAsync(string connection, CancellationToken token = default)
    {
        var fixture =
            JsonSerializer.Deserialize<Fixture>(
                await File.ReadAllTextAsync(
                    Path.Combine(AppContext.BaseDirectory, "RetainedNativeHistory.json"),
                    token
                ),
                JsonSerializerOptions.Web
            ) ?? throw new InvalidOperationException("Missing retained history fixture.");
        Require(
            fixture.ProducerPackageVersion == "1.0.0-local.1793799717115.g3b793e78"
                && fixture.ProducerMafVersion == "1.26.0.0",
            "Keep the old writer baseline."
        );
        var head = fixture
            .Session.GetProperty("stateBag")
            .GetProperty("gloaming:history:editor")
            .GetProperty("head")
            .GetString();
        var sessionKey = fixture.Snapshots.First().SessionKey;
        await using (var database = DemoContext.Open(connection))
        {
            await database.Database.EnsureCreatedAsync(token);
            await using var transaction = await database.Database.BeginTransactionAsync(token);
            database.AddRange(fixture.Snapshots);
            await database.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }

        using var client = new RecordingClient();
        await using (var database = DemoContext.Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(token);
            var agent = Agent(database, client);
            var session = await agent.DeserializeSessionAsync(
                fixture.Session,
                cancellationToken: token
            );
            await agent.RunAsync("current-branch-marker", session, cancellationToken: token);
            Require(client.Inputs.Count == 1, "Execute one requested provider turn.");
            Require(
                client.Inputs[0].Contains("retained-original-marker", StringComparison.Ordinal),
                "Read the retained old native message payload."
            );
            Require(
                !client.Inputs[0].Contains("abandoned-later-marker", StringComparison.Ordinal),
                "Select the retained exact history rather than latest."
            );
            var branch = await database
                .Set<AgentHistorySnapshot>()
                .AsNoTracking()
                .SingleAsync(
                    row =>
                        row.SessionKey == sessionKey
                        && row.Id != fixture.Snapshots[0].Id
                        && row.Id != fixture.Snapshots[1].Id,
                    token
                );
            Require(branch.ParentId == head, "Append to the referenced historical head.");
            await transaction.CommitAsync(token);
        }

        await using var foreign = DemoContext.Open(connection, "foreign-partition");
        using var deniedClient = new RecordingClient();
        var deniedAgent = Agent(foreign, deniedClient);
        var deniedSession = await deniedAgent.DeserializeSessionAsync(
            fixture.Session,
            cancellationToken: token
        );
        var rejected = false;
        try
        {
            await deniedAgent.RunAsync("must-not-run", deniedSession, cancellationToken: token);
        }
        catch (KeyNotFoundException)
        {
            rejected = true;
        }

        Require(
            rejected && deniedClient.Inputs.Count == 0,
            "Foreign history references must fail before a provider call."
        );
    }

    private static ChatClientAgent Agent(DemoContext database, RecordingClient client) =>
        new(
            client,
            new ChatClientAgentOptions
            {
                Id = "retained-history-agent",
                Name = "RetainedHistoryAgent",
                ChatHistoryProvider = new EfChatHistoryProvider<DemoContext>(
                    database,
                    database.Partition,
                    "document",
                    "editor"
                ),
            }
        );

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed record Fixture(
        string ProducerPackageVersion,
        string ProducerMafVersion,
        JsonElement Session,
        AgentHistorySnapshot[] Snapshots
    );
}
