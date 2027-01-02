using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.Agents.Behaviour;

// Holds the first save until it is opened. The store has chosen its sequence by then.
public sealed class SaveGate : SaveChangesInterceptor
{
    private readonly TaskCompletionSource _reached = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource _opened = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public Task Reached => _reached.Task;

    public void Open() => _opened.TrySetResult();

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        _reached.TrySetResult();
        await _opened.Task.WaitAsync(cancellationToken);
        return result;
    }
}
