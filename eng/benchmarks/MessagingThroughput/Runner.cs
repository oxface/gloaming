using System.Text.Json;

namespace MessagingThroughput;

// Runs each cell three times unless told otherwise. A run whose two probes differ by more than the
// factor is repeated once, unless the caller allows one attempt. Every run is appended to the results file; a cell that is complete in
// the file is not run again.
internal sealed class Runner(string file)
{
    private readonly HashSet<string> _done =
    [
        .. File.Exists(file)
            ? File.ReadLines(file)
                .Select(l => JsonElement.Parse(l))
                .Where(e => e.TryGetProperty("complete", out _))
                .Select(e => e.GetProperty("cell").GetString()!)
            : [],
    ];

    public async Task CellAsync(
        string cell,
        string metric,
        Func<Task<Dictionary<string, object>>> run,
        int runs = 3,
        int attempts = 2
    )
    {
        if (_done.Contains(cell))
        {
            Console.WriteLine($"skip {cell}");
            return;
        }

        for (int number = 1; number <= runs; number++)
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            Dictionary<string, object> result;
            try
            {
                result = await run();
            }
            catch (Exception failure)
            {
                Console.WriteLine($"{cell} run {number} FAILED {failure}");
                File.AppendAllText(
                    file,
                    JsonSerializer.Serialize(
                        new
                        {
                            cell,
                            run = number,
                            failed = failure.ToString(),
                        }
                    ) + "\n"
                );
                Environment.ExitCode = 1;
                return;
            }

            bool steady = result.GetValueOrDefault("steadyDisk") as bool? ?? true;
            // The first attempt of a repeated run stays in the file, marked as replaced.
            bool replaced = !steady && attempt < attempts;
            result["cell"] = cell;
            result["run"] = number;
            result["replaced"] = replaced;
            result["underLoad"] = !steady || result.GetValueOrDefault("gateOpen") is false;
            result["at"] = DateTime.UtcNow.ToString("s");
            result["loadEnd"] = Sys.Load();
            File.AppendAllText(file, JsonSerializer.Serialize(result) + "\n");
            Console.WriteLine(
                $"{DateTime.Now:HH:mm:ss} {cell} #{number}.{attempt} {metric}={result.GetValueOrDefault(metric)} probes {result.GetValueOrDefault("probeBefore")}/{result.GetValueOrDefault("probeAfter")} best {result.GetValueOrDefault("probeBest")} wait {result.GetValueOrDefault("gateWaitS")}s other={result.GetValueOrDefault("cpuOther")} sustained={result.GetValueOrDefault("sustained")} bad={string.Join(",", result.Keys.Where(k => k.All(char.IsUpper) || k == "log" || k == "intakeFailures"))}"
            );
            if (!replaced)
                break;
        }

        File.AppendAllText(file, JsonSerializer.Serialize(new { cell, complete = true }) + "\n");
    }
}
