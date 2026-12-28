namespace MessagingThroughput;

internal static class Stat
{
    public static double Pct(double[] sorted, double p) =>
        sorted.Length == 0
            ? double.NaN
            : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];

    public static void Add(
        Dictionary<string, object> result,
        string prefix,
        IEnumerable<double> values
    )
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0)
            return;

        result[prefix + "P50"] = Math.Round(Pct(sorted, .5), 2);
        result[prefix + "P95"] = Math.Round(Pct(sorted, .95), 2);
        result[prefix + "P99"] = Math.Round(Pct(sorted, .99), 2);
        result[prefix + "Max"] = Math.Round(sorted[^1], 2);
        result[prefix + "Mean"] = Math.Round(sorted.Average(), 2);
        result[prefix + "N"] = sorted.Length;
    }
}
