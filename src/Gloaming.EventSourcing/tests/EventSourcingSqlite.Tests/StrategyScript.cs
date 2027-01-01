namespace Gloaming.EventSourcing.Sqlite.Tests;

internal sealed record StrategyScript
{
    // Which failures the strategy repeats: every one unless set.
    public Func<Exception, bool> Repeats { get; init; } = _ => true;

    // Answers for the strategy's RetriesOnFailure.
    public Func<bool>? RetriesOnFailure { get; init; }

    // Runs inside the strategy's loop, after the operation returned.
    public Action? AfterOperation { get; init; }

    // Runs after the loop ended.
    public Action? AfterExecution { get; init; }

    // Whether the strategy puts the failure that it gives up on into one of its own.
    public bool Wraps { get; init; }
}
