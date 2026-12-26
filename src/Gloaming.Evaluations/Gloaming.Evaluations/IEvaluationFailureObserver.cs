namespace Gloaming.Evaluations;

/// <summary>Receives the exception that stopped an attempt.</summary>
/// <remarks>
/// The report keeps only the exception's type name; the observer receives the exception itself,
/// whatever status the attempt then records, so the caller can record its details where it
/// chooses.
/// </remarks>
public interface IEvaluationFailureObserver
{
    /// <summary>Handles the exception that stopped one attempt.</summary>
    /// <remarks>
    /// Called once per stopped attempt, concurrently when the run's concurrency is above 1. An
    /// exception from it fails the run after the attempts already running finish.
    /// </remarks>
    /// <param name="failure">The attempt's identity and the exception that stopped it.</param>
    void OnFailure(EvaluationFailure failure);
}
