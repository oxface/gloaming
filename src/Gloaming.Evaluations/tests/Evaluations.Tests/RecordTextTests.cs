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

    private sealed record CargoOutput(string Secret);
}
