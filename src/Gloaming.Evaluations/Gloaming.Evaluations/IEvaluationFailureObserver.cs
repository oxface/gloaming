namespace Gloaming.Evaluations;

/// <summary>
/// Receives the exception that stopped an attempt, whatever status the attempt then records. The
/// report keeps only the exception's type name; the observer receives the exception itself, so
/// the caller can record its details where it chooses.
/// </summary>
public interface IEvaluationFailureObserver
{
    /// <summary>
    /// Called once per stopped attempt, concurrently when the run's concurrency is above 1. An
    /// exception from it fails the run after the attempts already running finish.
    /// </summary>
    /// <param name="failure">The attempt's identity and the exception that stopped it.</param>
    void OnFailure(EvaluationFailure failure);
}
