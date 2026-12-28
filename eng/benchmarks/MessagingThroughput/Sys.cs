using System.Diagnostics;
using System.Globalization;

namespace MessagingThroughput;

internal static class Sys
{
    public static double Load() =>
        double.Parse(File.ReadAllText("/proc/loadavg").Split(' ')[0], CultureInfo.InvariantCulture);

    public sealed record Cpu(
        long At,
        double Total,
        double Idle,
        double Own,
        double Database,
        double Broker
    );

    private static readonly Dictionary<string, string?> Cgroups = [];

    private static double Container(string name)
    {
        if (!Cgroups.TryGetValue(name, out var path))
        {
            var info = new ProcessStartInfo("docker", $"inspect -f {{{{.Id}}}} {name}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(info)!;
            string id = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            Cgroups[name] = path =
                process.ExitCode == 0
                    ? $"/sys/fs/cgroup/system.slice/docker-{id}.scope/cpu.stat"
                    : null;
        }

        if (path is null || !File.Exists(path))
            return 0;

        return double.Parse(
                File.ReadLines(path).First().Split(' ')[1],
                CultureInfo.InvariantCulture
            ) / 1e6;
    }

    public static string DatabaseContainer = "";

    public static Cpu Read()
    {
        var parts = File.ReadLines("/proc/stat")
            .First()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Take(8)
            .Select(double.Parse)
            .ToArray();
        return new(
            Stopwatch.GetTimestamp(),
            parts.Sum() / 100,
            (parts[3] + parts[4]) / 100,
            Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds,
            DatabaseContainer == "" ? 0 : Container(DatabaseContainer),
            Container(Containers.Prefix + "kafka")
        );
    }

    // Average processors in use between two readings: this process, the database, the broker, and
    // everything else.
    public static Dictionary<string, object> Usage(Cpu a, Cpu b)
    {
        double seconds = Stopwatch.GetElapsedTime(a.At, b.At).TotalSeconds;
        double own = b.Own - a.Own,
            db = b.Database - a.Database,
            broker = b.Broker - a.Broker;
        double busy = b.Total - a.Total - (b.Idle - a.Idle);
        return new()
        {
            ["cpuClient"] = Math.Round(own / seconds, 2),
            ["cpuDb"] = Math.Round(db / seconds, 2),
            ["cpuBroker"] = Math.Round(broker / seconds, 2),
            ["cpuOther"] = Math.Round((busy - own - db - broker) / seconds, 2),
        };
    }
}
