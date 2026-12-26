namespace Gloaming.Evaluations;

/// <summary>The exception that stopped one attempt, for an <see cref="IEvaluationFailureObserver"/>.</summary>
/// <param name="CaseId">The attempt's case ID.</param>
/// <param name="TargetId">The attempt's target ID.</param>
/// <param name="Repetition">The attempt's one-based repetition number.</param>
/// <param name="Exception">The exception the attempt's callback or check threw.</param>
public sealed record EvaluationFailure(
    string CaseId,
    string TargetId,
    int Repetition,
    Exception Exception
);
