using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.EventSourcing.Tests;

public sealed class RecordTextTests
{
    [Fact]
    public void ActivationResult_AsText_NamesItsStatusAndOnlyTheFailureType()
    {
        var result = new ActivationResult(ActivationStatus.Activated, ThrownWithCargo());

        string text = result.ToString();

        Assert.Equal(
            "ActivationResult { Status = Activated, CleanupFailure = System.InvalidOperationException }",
            text
        );
        AssertNoCargo(text);
    }

    [Fact]
    public void ProjectionTurnResult_AsText_NamesItsPageByCountAndHeadAndOnlyTheFailureType()
    {
        var key = JsonElement.Parse("[\"cargo\"]");
        var page = new FeedPage(
            [new FeedEvent(41, "source", key, 1, key, key)],
            FeedCursor.Start(Guid.NewGuid()),
            42,
            true
        );
        var result = new ProjectionTurnResult(
            ProjectionTurnStatus.Applied,
            page,
            ThrownWithCargo()
        );

        string text = result.ToString();

        Assert.Equal(
            "ProjectionTurnResult { Status = Applied, EventCount = 1, ObservedHead = 42, CleanupFailure = System.InvalidOperationException }",
            text
        );
        AssertNoCargo(text);
    }

    [Fact]
    public void AggregateRegenerationResult_AsText_NamesItsOutcomeAndOnlyTheFailureType()
    {
        var result = new AggregateRegenerationResult(
            AggregateRegenerationStatus.Completed,
            2,
            new AggregateRebuildResult(7, DateTimeOffset.UnixEpoch),
            ThrownWithCargo()
        );

        string text = result.ToString();

        Assert.Equal(
            "AggregateRegenerationResult { Status = Completed, Attempts = 2, Version = 7, CleanupFailure = System.InvalidOperationException }",
            text
        );
        AssertNoCargo(text);
    }

    // Thrown, so that it carries a stack frame beside its message and inner exception.
    private static InvalidOperationException ThrownWithCargo()
    {
        var failure = Assert.Throws<InvalidOperationException>(ThrowCargo);
        Assert.Contains(nameof(ThrowCargo), failure.StackTrace, StringComparison.Ordinal);

        return failure;
    }

    private static void ThrowCargo() =>
        throw new InvalidOperationException("cargo-message", new ArgumentException("cargo-inner"));

    private static void AssertNoCargo(string text)
    {
        Assert.DoesNotContain("cargo", text, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(ThrowCargo), text, StringComparison.Ordinal);
    }
}
