namespace Gloaming.Messaging.WorkflowBehaviour;

// Lets two callers go on together, the given number of times, and then any caller at once.
internal sealed class Meeting(int times) : IDisposable
{
    private readonly SemaphoreSlim _arrivals = new(1, 1);
    private TaskCompletionSource _partner = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _waiting;
    private int _left = times;

    public async Task ArriveAsync(CancellationToken cancellationToken)
    {
        Task partner;
        await _arrivals.WaitAsync(cancellationToken);
        try
        {
            if (_left == 0)
                return;

            if (_waiting)
            {
                _waiting = false;
                _left--;
                _partner.SetResult();
                _partner = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return;
            }

            _waiting = true;
            partner = _partner.Task;
        }
        finally
        {
            _arrivals.Release();
        }

        await partner.WaitAsync(cancellationToken);
    }

    public void Dispose() => _arrivals.Dispose();
}
