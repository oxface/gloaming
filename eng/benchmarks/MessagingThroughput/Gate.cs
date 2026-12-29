using System.Diagnostics;
using System.Globalization;

namespace MessagingThroughput;

// Ten seconds of durable one-row commits on the database under test, before and after each run. A
// run starts when the median is within 1.5 times the best value seen on that database, or after
// thirty minutes, and is then marked.
internal sealed class Gate(Db db, string bestFile)
{
    public static Gate? Current;
    public const double Factor = 1.5;

    // What the program waits after a run before it probes again.
    public const double SettleSeconds = 2;
    public double Seconds = 10,
        LimitMinutes = 30;
    private double Best =>
        File.Exists(bestFile)
            ? double.Parse(File.ReadAllText(bestFile), CultureInfo.InvariantCulture)
            : double.MaxValue;

    public Task PrepareAsync() => db.CreateAsync("perfprobe");

    public async Task<double> ProbeAsync()
    {
        await using var connection = await db.OpenAsync();
        List<double> times = [];
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < Seconds)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO bench.orders (id, amount) VALUES (@id, 1)";
            Producing.Add(command, "id", Guid.NewGuid());
            long t = Stopwatch.GetTimestamp();
            await command.ExecuteNonQueryAsync();
            times.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
        }

        double median = Math.Round(Stat.Pct([.. times.Order()], .5), 3);
        if (median < Best)
            File.WriteAllText(bestFile, median.ToString(CultureInfo.InvariantCulture));
        return median;
    }

    public async Task OpenAsync(Dictionary<string, object> result)
    {
        if (new DriveInfo(".").AvailableFreeSpace / 1e9 is var disk and < 16)
            throw new InvalidOperationException($"Only {disk:F1} GB free on this disk.");

        var clock = Stopwatch.StartNew();
        double probe = await ProbeAsync();
        while (probe > Best * Factor && clock.Elapsed.TotalMinutes < LimitMinutes)
        {
            await Task.Delay(5000);
            probe = await ProbeAsync();
        }

        result["probeBefore"] = probe;
        result["probeBest"] = Best;
        result["gateOpen"] = probe <= Best * Factor;
        result["gateWaitS"] = Math.Round(clock.Elapsed.TotalSeconds);
    }

    public async Task CloseAsync(Dictionary<string, object> result)
    {
        // The run's own dirty pages and commits are written before the second probe.
        await Task.Delay(TimeSpan.FromSeconds(SettleSeconds));
        double before = (double)result["probeBefore"],
            after = await ProbeAsync();
        result["probeAfter"] = after;
        result["steadyDisk"] = Math.Max(before, after) <= Math.Min(before, after) * Factor;
    }
}
