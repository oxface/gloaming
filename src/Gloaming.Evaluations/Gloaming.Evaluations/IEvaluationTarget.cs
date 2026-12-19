namespace Gloaming.Evaluations;

/// <summary>
/// An explicitly selected implementation under evaluation. The runner reads its identity once,
/// before any attempt, and calls <see cref="ExecuteAsync"/> once per attempt.
/// </summary>
/// <typeparam name="TInput">The case input the target receives.</typeparam>
/// <typeparam name="TOutput">The typed output the checks score.</typeparam>
public interface IEvaluationTarget<TInput, TOutput>
{
    /// <summary>Nonblank target ID, unique among the run's targets.</summary>
    string Id { get; }

    /// <summary>Nonblank implementation version, recorded in the report.</summary>
    string Version { get; }

    /// <summary>The provenance of the target's evidence.</summary>
    EvaluationExecutionKind Kind { get; }

    /// <summary>Consumer provenance, such as prompt, model or options versions; keys and values are nonblank. Empty when there is none.</summary>
    IReadOnlyDictionary<string, string> Metadata { get; }

    /// <summary>
    /// Produces the output from one attempt's input. The target creates and disposes fresh
    /// application scopes and other operation resources here; the runner awaits it, including
    /// its cleanup, and calls it concurrently when the run's concurrency is above 1.
    /// </summary>
    /// <param name="input">The attempt's input, created for this attempt.</param>
    /// <param name="execution">The attempt's execution state: chat-call budget and artifacts.</param>
    /// <param name="cancellationToken">Signals caller cancellation or the attempt deadline.</param>
    ValueTask<TOutput> ExecuteAsync(
        TInput input,
        EvaluationExecution execution,
        CancellationToken cancellationToken
    );
}
