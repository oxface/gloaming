namespace MessagingThroughput;

// Cumulative server counters; a run reports the difference between two readings.
internal sealed class Counters : Dictionary<string, double>
{
    public static Counters Diff(Counters before, Counters after)
    {
        var diff = new Counters();
        foreach (var (key, value) in after)
            if (value - before.GetValueOrDefault(key) is var d && d != 0)
                diff[key] = d;
        return diff;
    }
}
