namespace Gloaming.Evaluations;

/// <summary>A consumer's versioned set of cases and the checks that score them.</summary>
/// <typeparam name="TInput">The input a target receives.</typeparam>
/// <typeparam name="TOutput">The typed outcome.</typeparam>
/// <param name="Id">Nonblank suite ID, recorded in the report.</param>
/// <param name="DatasetVersion">
/// Nonblank consumer-supplied version of the cases, recorded in the report.
/// </param>
/// <param name="Cases">The cases; IDs are nonblank and ordinally unique.</param>
/// <param name="Checks">
/// The checks; IDs and declared metric names are nonblank and ordinally unique across the suite.
/// </param>
public sealed record EvaluationSuite<TInput, TOutput>(
    string Id,
    string DatasetVersion,
    IReadOnlyList<EvaluationCase<TInput, TOutput>> Cases,
    IReadOnlyList<IEvaluationCheck<TInput, TOutput>> Checks
);
