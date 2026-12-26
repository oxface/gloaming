namespace Gloaming.Evaluations;

/// <summary>An implementation under evaluation.</summary>
/// <remarks>
/// The runner reads its identity once, before any attempt, and calls <see cref="ExecuteAsync"/>
/// at most once per attempt.
/// </remarks>
/// <typeparam name="TInput">The case input the target receives.</typeparam>
/// <typeparam name="TOutput">The typed output the checks score.</typeparam>
public interface IEvaluationTarget<TInput, TOutput>
{
    /// <summary>Nonblank target ID, unique among the run's targets.</summary>
    string Id { get; }

    /// <summary>Nonblank implementation version, recorded in the report.</summary>
    string Version { get; }

    /// <summary>Where the target's output comes from.</summary>
    EvaluationExecutionKind Kind { get; }

    /// <summary>
    /// What the consumer records about the target, such as prompt, model or options versions.
    /// </summary>
    /// <remarks>Keys and values are nonblank. Empty when there is none.</remarks>
    IReadOnlyDictionary<string, string> Metadata { get; }

    /// <summary>Produces the output from one attempt's input.</summary>
    /// <remarks>
    /// The target creates and disposes fresh application scopes and other resources of the attempt
    /// here; the runner awaits it, including its cleanup, and calls it concurrently when the run's
    /// concurrency is above 1.
    /// </remarks>
    /// <param name="input">The attempt's input, created for this attempt.</param>
    /// <param name="execution">The attempt's state: the chat-call budget and artifacts.</param>
    /// <param name="cancellationToken">Signals caller cancellation or the attempt deadline.</param>
    /// <returns>The output that the checks score.</returns>
    ValueTask<TOutput> ExecuteAsync(
        TInput input,
        EvaluationExecution execution,
        CancellationToken cancellationToken
    );
}
