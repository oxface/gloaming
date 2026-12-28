using System.Globalization;
using System.Text.Json;

namespace MessagingThroughput;

// One Markdown line for each cell of a results file: the median of its runs, and the range when
// they differ.
internal static class Report
{
    private const string DefaultFields =
        "rate,medianMs,commitP50,commitP99,latencyP50,latencyP95,latencyP99,cpuClient,cpuDb,cpuBroker,cpuOther";

    public static void Print(string file, string? prefix, string? fields)
    {
        var rows = File.ReadLines(file)
            .Select(line => JsonElement.Parse(line))
            .Where(row => !row.TryGetProperty("complete", out _))
            .ToArray();
        string[] columns = (fields ?? DefaultFields).Split(',');
        double best = rows.Where(row => row.TryGetProperty("probeBefore", out _))
            .Select(row => Number(row, "probeBefore"))
            .DefaultIfEmpty(0)
            .Min();

        Console.WriteLine(
            $"| cell | runs | {string.Join(" | ", columns)} | probe before ms | probe after ms | flags |"
        );
        Console.WriteLine(string.Concat(Enumerable.Repeat("|---", columns.Length + 5)) + "|");
        foreach (var cell in rows.GroupBy(row => row.GetProperty("cell").GetString()!))
        {
            if (!cell.Key.StartsWith(prefix ?? "", StringComparison.Ordinal))
                continue;

            var used = cell.Where(row =>
                    !Is(row, "replaced") && !row.TryGetProperty("failed", out _)
                )
                .ToArray();
            var flags = used.SelectMany(row => row.EnumerateObject())
                .Select(property => property.Name)
                .Where(name => name.All(char.IsUpper) || name is "log" or "intakeFailures")
                .ToHashSet();
            if (cell.Any(row => row.TryGetProperty("failed", out _)))
                flags.Add("FAILED");

            if (used.Any(row => Is(row, "underLoad") || Number(row, "probeBefore") > 1.5 * best))
                flags.Add("under load");

            Console.WriteLine(
                $"| {cell.Key} | {used.Length} of {cell.Count()} | "
                    + string.Join(" | ", columns.Select(column => Summary(used, column)))
                    + $" | {Range(used, "probeBefore")} | {Range(used, "probeAfter")}"
                    + $" | {string.Join(" ", flags.Order(StringComparer.Ordinal))} |"
            );
        }
    }

    private static bool Is(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static double Number(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : 0;

    private static string Text(double value) => value.ToString("G6", CultureInfo.InvariantCulture);

    private static string Range(JsonElement[] runs, string name) =>
        runs.Length == 0
            ? ""
            : $"{Text(runs.Min(row => Number(row, name)))} to {Text(runs.Max(row => Number(row, name)))}";

    private static string Summary(JsonElement[] runs, string name)
    {
        double[] values = runs.Where(row =>
                row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            )
            .Select(row => Number(row, name))
            .Order()
            .ToArray();
        if (values.Length == 0)
            return "";

        double median = (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
        return values[0] == values[^1]
            ? Text(median)
            : $"{Text(median)} ({Text(values[0])} to {Text(values[^1])})";
    }
}
