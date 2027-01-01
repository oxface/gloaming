using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// An execution strategy of an application's own, with one retry and no delay, that misbehaves as its
// script says. Like EF's strategies, it leaves a call inside another strategy alone.
internal sealed class ScriptedStrategy(
    ExecutionStrategyDependencies dependencies,
    StrategyScript script
) : ExecutionStrategy(dependencies, maxRetryCount: 1, TimeSpan.Zero)
{
    public override bool RetriesOnFailure =>
        script.RetriesOnFailure is { } retries ? retries() : base.RetriesOnFailure;

    protected override bool ShouldRetryOn(Exception exception) => script.Repeats(exception);

    public override async Task<TResult> ExecuteAsync<TState, TResult>(
        TState state,
        Func<DbContext, TState, CancellationToken, Task<TResult>> operation,
        Func<DbContext, TState, CancellationToken, Task<ExecutionResult<TResult>>>? verifySucceeded,
        CancellationToken cancellationToken = default
    )
    {
        if (Current is not null)
            return await base.ExecuteAsync(state, operation, verifySucceeded, cancellationToken);

        TResult result;
        try
        {
            result = await base.ExecuteAsync(
                state,
                async (context, given, token) =>
                {
                    var returned = await operation(context, given, token);
                    script.AfterOperation?.Invoke();
                    return returned;
                },
                verifySucceeded,
                cancellationToken
            );
        }
        catch (Exception failure) when (script.Wraps)
        {
            throw new InvalidOperationException("The strategy gave up.", failure);
        }

        script.AfterExecution?.Invoke();
        return result;
    }
}
