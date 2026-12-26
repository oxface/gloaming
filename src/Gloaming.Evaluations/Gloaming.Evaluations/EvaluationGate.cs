using Microsoft.Extensions.AI.Evaluation;

namespace Gloaming.Evaluations;

/// <summary>
/// Judges whether a <c>Microsoft.Extensions.AI.Evaluation</c> <see cref="EvaluationResult"/>
/// passes.
/// </summary>
/// <remarks>
/// <see cref="EvaluationRunner"/> applies this rule to each attempt's metrics and its checks'
/// declared metric names; call it directly to judge a standalone result, such as one returned by
/// an <see cref="IEvaluator"/>.
/// </remarks>
public static class EvaluationGate
{
    /// <summary>
    /// Returns whether every expected metric is present in <paramref name="result"/> and passes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An empty <paramref name="expectedMetrics"/> never passes, so a result with no stated
    /// expectation is not accepted. Metrics in <paramref name="result"/> that are not expected are
    /// ignored.
    /// </para>
    /// <para>Each expected metric passes only when all of the following hold:</para>
    /// <list type="bullet">
    /// <item><description>
    /// <paramref name="result"/> contains a metric under that name.
    /// </description></item>
    /// <item><description>
    /// It has an <see cref="EvaluationMetric.Interpretation"/> whose
    /// <see cref="EvaluationMetricInterpretation.Failed"/> is <see langword="false"/>.
    /// </description></item>
    /// <item><description>
    /// The interpretation's <see cref="EvaluationMetricInterpretation.Rating"/> is a defined
    /// <see cref="EvaluationRating"/> other than <see cref="EvaluationRating.Unknown"/> and
    /// <see cref="EvaluationRating.Inconclusive"/>.
    /// </description></item>
    /// <item><description>
    /// None of its <see cref="EvaluationMetric.Diagnostics"/> has
    /// <see cref="EvaluationDiagnosticSeverity.Error"/> severity; warning and informational
    /// diagnostics don't fail it.
    /// </description></item>
    /// <item><description>
    /// A <see cref="BooleanMetric"/> has the value <see langword="true"/>.
    /// </description></item>
    /// <item><description>
    /// A <see cref="StringMetric"/> has a non-null value; an empty string passes.
    /// </description></item>
    /// <item><description>A <see cref="NumericMetric"/> has a finite value.</description></item>
    /// </list>
    /// <para>
    /// Other metric types pass on their interpretation and diagnostics alone. The gate imposes no
    /// rating threshold or numeric scale: the interpretation's <c>Failed</c> flag decides
    /// acceptance, so a <see cref="EvaluationRating.Poor"/> rating that isn't marked failed passes.
    /// </para>
    /// </remarks>
    /// <param name="result">The evaluation result to judge.</param>
    /// <param name="expectedMetrics">
    /// The names of the metrics that must be present and pass.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if every expected metric passes; otherwise <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="result"/> or <paramref name="expectedMetrics"/> is <see langword="null"/>.
    /// </exception>
    public static bool Passed(EvaluationResult result, IEnumerable<string> expectedMetrics)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(expectedMetrics);

        var names = expectedMetrics.ToArray();
        return names.Length > 0
            && names.All(name =>
                result.Metrics.TryGetValue(name, out var metric)
                && metric.Interpretation
                    is {
                        Failed: false,
                        Rating: not (EvaluationRating.Unknown or EvaluationRating.Inconclusive)
                    }
                && Enum.IsDefined(metric.Interpretation.Rating)
                && metric.Diagnostics?.All(x => x.Severity != EvaluationDiagnosticSeverity.Error)
                    != false
                && metric is not BooleanMetric { Value: not true }
                && metric is not StringMetric { Value: null }
                && (
                    metric is not NumericMetric numeric
                    || numeric.Value is { } value && double.IsFinite(value)
                )
            );
    }
}
