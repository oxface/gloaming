namespace Gloaming.Evaluations;

internal sealed class EvaluationCallBudget(int maximum)
{
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);

    public bool TrySpend()
    {
        while (true)
        {
            var current = Volatile.Read(ref _calls);
            if (current >= maximum)
                return false;

            if (Interlocked.CompareExchange(ref _calls, current + 1, current) == current)
                return true;
        }
    }
}
