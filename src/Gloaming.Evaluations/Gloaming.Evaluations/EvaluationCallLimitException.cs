namespace Gloaming.Evaluations;

/// <summary>A wrapped chat client refused a call because the run's call budget is spent.</summary>
/// <remarks>The call did not reach the wrapped client.</remarks>
public sealed class EvaluationCallLimitException : InvalidOperationException
{
    /// <summary>Creates the refusal of a call over the budget.</summary>
    public EvaluationCallLimitException()
        : base("The evaluation model-call budget is exhausted.") { }
}
