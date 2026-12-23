using System.Text.Json;
using Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.RecurrenceProof;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Messaging.RecurrencePostgres.IntegrationTests;

// How a generation ends: bounded stopping, replacement by another key and unreadable progress.
public sealed class RecurrenceLifecycleTests(PostgreSqlFixture postgres) : RecurrenceProof(postgres)
{
    private const string InvalidProgress = "Unsupported or invalid retained recurrence progress.";
    private const string Row = "row_to_json(intents)::text";

    [Fact]
    public async Task Stop_InBoundedCalls_CancelsPendingOccurrencesAndKeepsReleasedOnes()
    {
        var definition = Interval(MissedOccurrences.CatchUp(3));
        string connection = await SetupAsync(definition);
        await PlanAsync(connection, definition, Anchor.AddMinutes(15));
        await WriteAsync(connection, async database =>
        {
            Assert.Single(
                await RecurrenceDatabase.DueIntents.ReleaseAsync(
                    database.Transaction,
                    Key.ScopeKey,
                    Anchor.AddMinutes(5),
                    1,
                    Token
                )
            );
            return true;
        });
        Assert.Equal(new(1, true), await StopAsync(connection, 1));
        Assert.Equal(new(0, 0, false), await PlanAsync(connection, definition, Anchor.AddDays(1)));
        Assert.Equal(new(1, false), await StopAsync(connection, 1));
        Assert.Equal(new(0, false), await StopAsync(connection, 1));
        await using var read = RecurrenceDatabase.Open(connection);
        Assert.Equal(
            RecurringIntentState.Stopped,
            (await read.Set<RecurringIntentRow>().SingleAsync(Token)).State
        );
        Assert.Equal(
            2,
            await read.Set<DueIntentRow>()
                .CountAsync(row => row.State == DueIntentState.Cancelled, Token)
        );
        Assert.Equal(
            1,
            await read.Set<DueIntentRow>()
                .CountAsync(row => row.State == DueIntentState.Released, Token)
        );
        Assert.Equal(1, await read.Set<OutboxRow>().CountAsync(Token));
    }

    [Fact]
    public async Task ReplacementGeneration_AfterAStop_HasNewIdentitiesWhileTheOldStagesNothing()
    {
        var definition = Interval(MissedOccurrences.Skip);
        string connection = await SetupAsync(definition);
        await PlanAsync(connection, definition, Anchor);
        await StopAsync(connection, 100);
        var replacement = new RecurringIntentKey(
            Key.ScopeKey,
            Key.ScheduleId,
            Guid.Parse("00000000-0000-0000-0000-000000000053")
        );
        await RegisterAsync(connection, replacement, definition);
        await WriteAsync(connection, database =>
            RecurrenceDatabase.Recurrence.PlanAsync(
                database.Transaction,
                replacement,
                definition,
                Anchor,
                100,
                Maintenance,
                Token
            )
        );
        Assert.Equal(new(0, 0, false), await PlanAsync(connection, definition, Anchor));
        await using var read = RecurrenceDatabase.Open(connection);
        var rows = await read.Set<DueIntentRow>().ToArrayAsync(Token);
        Assert.Equal(2, rows.Length);
        Assert.Equal(2, rows.Select(row => row.MessageId).Distinct().Count());
        Assert.Equal(2, rows.Select(row => row.OccurrenceId).Distinct().Count());
        Assert.Equal(2, rows.Select(row => row.ScheduleId).Distinct().Count());
        Assert.Equal(1, rows.Count(row => row.State == DueIntentState.Cancelled));
        Assert.Equal(1, rows.Count(row => row.State == DueIntentState.Pending));
    }

    // Direct SQL can retain progress that planning cannot rebuild. Planning refuses it with
    // InvalidDataException before any change; stopping reads no progress, so it still disposes
    // the generation and its pending occurrences.
    [Theory]
    [InlineData("malformed")]
    [InlineData("null")]
    [InlineData("protocol")]
    [InlineData("offset")]
    [InlineData("inconsistent")]
    public async Task Generation_WithUnreadableProgress_IsRejectedAsCorruptByPlanningButCanBeStopped(
        string defect
    )
    {
        (string progress, string message, Type? inner) = defect switch
        {
            "malformed" => ("'not json'", InvalidProgress, typeof(JsonException)),
            "null" => ("'null'", InvalidProgress, null),
            "protocol" => (Retained("'{Protocol}', '2'"), InvalidProgress, null),
            "offset" => (
                Retained("'{Observed}', '\"2026-11-04T01:10:00+01:00\"'"),
                InvalidProgress,
                typeof(ArgumentException)
            ),
            "inconsistent" => (
                Retained("'{Candidate}', '\"2026-11-04T00:05:00+00:00\"'"),
                "Inconsistent retained recurrence progress.",
                null
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(defect)),
        };
        var definition = Interval(MissedOccurrences.CatchUp(3));
        string connection = await SetupAsync(definition);
        Assert.Equal(
            new(3, 2, false),
            await PlanAsync(connection, definition, Anchor.AddMinutes(10))
        );
        await UpdateAsync(connection, $"progress = {progress}");
        string retained = await DigestAsync(connection, "progress");
        string row = await DigestAsync(connection, Row);

        var refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PlanAsync(connection, definition, Anchor.AddMinutes(20))
        );
        Assert.Equal(message, refused.Message);
        if (inner is null)
            Assert.Null(refused.InnerException);
        else
            Assert.IsAssignableFrom(inner, refused.InnerException);

        Assert.Equal(row, await DigestAsync(connection, Row));
        Assert.Equal(new(3, false), await StopAsync(connection, 100));
        await using var read = RecurrenceDatabase.Open(connection);
        var stopped = await read.Set<RecurringIntentRow>().SingleAsync(Token);
        Assert.Equal(RecurringIntentState.Stopped, stopped.State);
        Assert.Equal(retained, await DigestAsync(connection, "progress"));
        Assert.All(await read.Set<DueIntentRow>().ToArrayAsync(Token), occurrence =>
            Assert.Equal(DueIntentState.Cancelled, occurrence.State)
        );
        Assert.Empty(await read.Set<OutboxRow>().ToArrayAsync(Token));

        static string Retained(string change) => $"jsonb_set(progress::jsonb, {change})::text";
    }

    private static async Task<string> DigestAsync(string connection, string expression)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            $"SELECT md5({expression}) FROM recurrence.recurring_intents intents",
            database
        );
        return (string)(await command.ExecuteScalarAsync(Token))!;
    }
}
