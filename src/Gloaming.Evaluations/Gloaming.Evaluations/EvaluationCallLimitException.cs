namespace Gloaming.Evaluations;

/// <summary>The runner rejected a wrapped physical call before invoking its transport.</summary>
public sealed class EvaluationCallLimitException : InvalidOperationException
{
    /// <summary>Reports that the case's model-call budget is spent.</summary>
    public EvaluationCallLimitException()
        : base("The evaluation model-call budget is exhausted.") { }
}
