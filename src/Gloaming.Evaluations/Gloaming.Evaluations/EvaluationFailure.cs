namespace Gloaming.Evaluations;

/// <summary>
/// The exception that stopped one attempt, for an <see cref="IEvaluationFailureObserver"/>.
/// </summary>
/// <param name="CaseId">The attempt's case ID.</param>
/// <param name="TargetId">The attempt's target ID.</param>
/// <param name="Repetition">The attempt's one-based repetition number.</param>
/// <param name="Exception">The exception that stopped the attempt.</param>
public sealed record EvaluationFailure(
    string CaseId,
    string TargetId,
    int Repetition,
    Exception Exception
)
{
    /// <summary>Names the stopped attempt without the exception's message or stack trace.</summary>
    /// <returns>The case and target IDs, repetition and the exception's type name.</returns>
    public override string ToString() =>
        $"{nameof(EvaluationFailure)} {{ {nameof(CaseId)} = {CaseId}, {nameof(TargetId)} = {TargetId}, {nameof(Repetition)} = {Repetition}, {nameof(Exception)} = {Exception.GetType().FullName} }}";
}
