using Gloaming.Evaluations;
using Microsoft.Extensions.AI.Evaluation;

namespace Gloaming.Evaluations.Tests;

public sealed class EvaluationGateTests
{
    private const string Name = "M";

    // Each case breaks at most one rule, so removing a rule from the gate fails only its cases.
    private static readonly Dictionary<
        string,
        (Func<EvaluationMetric?> Metric, bool Passes)
    > Cases = new(StringComparer.Ordinal)
    {
        ["boolean-true"] = (() => Interpreted(new BooleanMetric(Name, true)), true),
        ["string-value"] = (() => Interpreted(new StringMetric(Name, "accepted")), true),
        ["string-empty"] = (() => Interpreted(new StringMetric(Name, "")), true),
        ["numeric-finite"] = (() => Interpreted(new NumericMetric(Name, 0.5)), true),
        ["other-metric-type"] = (() => Interpreted(new EvaluationMetric(Name)), true),
        ["poor-not-failed"] = (
            () => Interpreted(new BooleanMetric(Name, true), EvaluationRating.Poor),
            true
        ),
        ["warning-diagnostics"] = (
            () =>
                Diagnosed(
                    EvaluationDiagnosticSeverity.Warning,
                    EvaluationDiagnosticSeverity.Informational
                ),
            true
        ),
        ["missing"] = (() => null, false),
        ["no-interpretation"] = (() => new BooleanMetric(Name, true), false),
        ["interpretation-failed"] = (
            () => Interpreted(new BooleanMetric(Name, true), failed: true),
            false
        ),
        ["unknown-rating"] = (
            () => Interpreted(new BooleanMetric(Name, true), EvaluationRating.Unknown),
            false
        ),
        ["inconclusive-rating"] = (
            () => Interpreted(new BooleanMetric(Name, true), EvaluationRating.Inconclusive),
            false
        ),
        ["undefined-rating"] = (
            () => Interpreted(new BooleanMetric(Name, true), (EvaluationRating)99),
            false
        ),
        ["error-diagnostic"] = (
            () =>
                Diagnosed(EvaluationDiagnosticSeverity.Warning, EvaluationDiagnosticSeverity.Error),
            false
        ),
        ["boolean-false"] = (() => Interpreted(new BooleanMetric(Name, false)), false),
        ["boolean-null"] = (() => Interpreted(new BooleanMetric(Name, null)), false),
        ["string-null"] = (() => Interpreted(new StringMetric(Name, null)), false),
        ["numeric-null"] = (() => Interpreted(new NumericMetric(Name, null)), false),
        ["numeric-nan"] = (() => Interpreted(new NumericMetric(Name, double.NaN)), false),
        ["numeric-positive-infinity"] = (
            () => Interpreted(new NumericMetric(Name, double.PositiveInfinity)),
            false
        ),
        ["numeric-negative-infinity"] = (
            () => Interpreted(new NumericMetric(Name, double.NegativeInfinity)),
            false
        ),
    };

    public static TheoryData<string> CaseNames => [.. Cases.Keys];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void ExpectedMetric_PassesOnlyWhenEveryRuleHolds(string condition)
    {
        var (metric, passes) = Cases[condition];

        Assert.Equal(passes, EvaluationGate.Passed(Result(metric()), [Name]));
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task Runner_AppliesTheSameRuleToEachAttempt(string condition)
    {
        var (metric, passes) = Cases[condition];
        var suite = new EvaluationSuite<int, int>(
            "gate",
            "dataset-v1",
            [new("one", () => 1, 1)],
            [new("check", "v1", [Name], (_, _, _) => new(Result(metric())))]
        );

        var report = await EvaluationRunner.RunAsync(
            suite,
            [new("target", "v1", EvaluationExecutionKind.Deterministic, (x, _, _) => new(x))],
            cancellationToken: TestContext.Current.CancellationToken
        );

        Assert.Equal(
            passes ? EvaluationStatus.Passed : EvaluationStatus.Failed,
            Assert.Single(report.Attempts).Status
        );
    }

    [Fact]
    public void EmptyExpectedList_NeverPasses()
    {
        Assert.False(EvaluationGate.Passed(new EvaluationResult(), []));
        Assert.False(EvaluationGate.Passed(Result(Interpreted(new BooleanMetric(Name, true))), []));
    }

    [Fact]
    public void EveryExpectedMetric_MustPass_AndUnexpectedMetricsAreIgnored()
    {
        var result = new EvaluationResult(
            Interpreted(new BooleanMetric("Exact", true)),
            Interpreted(new NumericMetric("Score", 4)),
            Interpreted(new BooleanMetric("Unexpected", false))
        );

        Assert.True(EvaluationGate.Passed(result, ["Exact", "Score"]));
        Assert.False(EvaluationGate.Passed(result, ["Exact", "Unexpected"]));
        Assert.False(EvaluationGate.Passed(result, ["Exact", "Absent"]));
    }

    [Fact]
    public void NullArguments_Throw()
    {
        Assert.Equal(
            "result",
            Assert
                .Throws<ArgumentNullException>(() => EvaluationGate.Passed(null!, [Name]))
                .ParamName
        );
        Assert.Equal(
            "expectedMetrics",
            Assert
                .Throws<ArgumentNullException>(() =>
                    EvaluationGate.Passed(new EvaluationResult(), null!)
                )
                .ParamName
        );
    }

    private static EvaluationResult Result(EvaluationMetric? metric) =>
        metric is null ? new() : new(metric);

    private static T Interpreted<T>(
        T metric,
        EvaluationRating rating = EvaluationRating.Good,
        bool failed = false
    )
        where T : EvaluationMetric
    {
        metric.Interpretation = new(rating, failed);
        return metric;
    }

    private static BooleanMetric Diagnosed(params EvaluationDiagnosticSeverity[] severities)
    {
        var metric = Interpreted(new BooleanMetric(Name, true));
        metric.AddDiagnostics(severities.Select(x => new EvaluationDiagnostic(x, "diagnostic")));
        return metric;
    }
}
