using System.Text.Json;
using Microsoft.Extensions.AI.Evaluation;

namespace Gloaming.Evaluations.Tests;

public sealed class RecordTextTests
{
    [Fact]
    public void EvaluationCase_AsText_NamesItsIdAndNoCargo()
    {
        var evaluationCase = new EvaluationCase<string, string>(
            "case-1",
            () => "cargo",
            "cargo",
            ["cargo"]
        );

        Assert.Equal("EvaluationCase { Id = case-1 }", evaluationCase.ToString());
    }

    [Fact]
    public void EvaluationObservation_AsText_HoldsNoCargo()
    {
        var observation = new EvaluationObservation<string, string>("cargo", "cargo", "cargo");

        Assert.Equal("EvaluationObservation", observation.ToString());
    }

    [Fact]
    public void EvaluationAttempt_AsText_NamesItsCaseAndNoCargo()
    {
        var attempt = new EvaluationAttempt<CargoOutput>(
            "case-1",
            "target-1",
            2,
            EvaluationStatus.Failed,
            true,
            new CargoOutput("cargo"),
            new EvaluationResult(new StringMetric("cargo", "cargo")),
            TimeSpan.FromSeconds(3),
            4,
            "cargo",
            new Dictionary<string, JsonElement> { ["cargo"] = JsonElement.Parse("\"cargo\"") }
        );

        Assert.Equal(
            "EvaluationAttempt { CaseId = case-1, TargetId = target-1, Repetition = 2, Status = Failed }",
            attempt.ToString()
        );
    }

    [Fact]
    public void EvaluationFailure_AsText_NamesItsAttemptAndOnlyTheExceptionType()
    {
        var failure = new EvaluationFailure("case-1", "target-1", 2, ThrownWithCargo());

        string text = failure.ToString();

        Assert.Equal(
            "EvaluationFailure { CaseId = case-1, TargetId = target-1, Repetition = 2, Exception = System.InvalidOperationException }",
            text
        );
        Assert.DoesNotContain("cargo", text, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(ThrowCargo), text, StringComparison.Ordinal);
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

    private sealed record CargoOutput(string Secret);
}
