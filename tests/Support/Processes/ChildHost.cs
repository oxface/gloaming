using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit.Sdk;

namespace Gloaming.Tests.Infrastructure;

// Launch the built executable, rather than an in-process approximation of its DI graph.
// This Linux CI harness only signals/kills processes it created itself.
public sealed class ChildHost : IAsyncDisposable
{
    private readonly Process _process;
    private readonly ConcurrentQueue<string> _output = new();
    private readonly ConcurrentQueue<string> _standardOutput = new();
    private readonly ConcurrentQueue<string> _standardError = new();
    private readonly Task[] _drains;
    private readonly string[] _secrets;

    public ChildHost(
        Assembly executable,
        Dictionary<string, string> environment,
        params string[] arguments
    )
    {
        _secrets = environment
            .Where(item =>
                item.Value.Contains("Password=", StringComparison.OrdinalIgnoreCase)
                || item.Value.StartsWith("amqp", StringComparison.Ordinal)
                || item.Key.EndsWith("_TOKEN", StringComparison.OrdinalIgnoreCase)
            )
            .Select(item => item.Value)
            .Where(value => value.Length > 0)
            .ToArray();
        // A shell without job control starts a background job with SIGINT ignored. Child processes
        // inherit that and .NET keeps it, so an interrupt would never reach the host. env resets it
        // and then becomes the host, which keeps the process ID.
        var start = new ProcessStartInfo("env")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("--default-signal=INT");
        start.ArgumentList.Add(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet");
        start.ArgumentList.Add(Application(executable));
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);

        // A role must not accidentally depend on the developer's ambient sample settings.
        foreach (
            string key in start
                .Environment.Keys.Where(key =>
                    key.StartsWith("ConnectionStrings__", StringComparison.OrdinalIgnoreCase)
                    || key.StartsWith("RabbitMQ__", StringComparison.OrdinalIgnoreCase)
                    || key.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase)
                )
                .ToArray()
        )
            start.Environment.Remove(key);

        foreach (var (key, value) in environment)
            start.Environment[key] = value;

        start.Environment["Logging__LogLevel__Microsoft.EntityFrameworkCore"] = "Warning";
        start.Environment["Logging__Console__FormatterOptions__ColorBehavior"] = "Disabled";
        _process = Process.Start(start)
            ?? throw new InvalidOperationException("Child host did not start.");
        _drains =
        [
            DrainAsync(_process.StandardOutput, _standardOutput),
            DrainAsync(_process.StandardError, _standardError),
        ];
    }

    public string Output => string.Join(Environment.NewLine, _output);

    // Finite executable assertions retain the separate streams and native line endings.
    public string StandardOutput => Lines(_standardOutput);
    public string StandardError => Lines(_standardError);

    public async Task<string> WaitForOutputAsync(string fragment, CancellationToken cancellation)
    {
        while (true)
        {
            string? line = _output.FirstOrDefault(line =>
                line.Contains(fragment, StringComparison.Ordinal)
            );
            if (line is not null)
                return line;

            try
            {
                if (_process.HasExited)
                {
                    var exited = await ExitedAsync($"it wrote '{fragment}'", cancellation);
                    // Exit can precede the drain publishing the child's final line.
                    return _output.FirstOrDefault(value =>
                        value.Contains(fragment, StringComparison.Ordinal)
                    ) ?? throw exited;
                }

                await Task.Delay(50, cancellation);
            }
            catch (OperationCanceledException failure) when (cancellation.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Host did not report '{fragment}'.{Environment.NewLine}{Output}",
                    failure
                );
            }
        }
    }

    // Waits for a condition that only the running host can bring about, such as a lock it waits for.
    public async Task WaitWhileRunningAsync(
        Func<CancellationToken, Task> wait,
        CancellationToken cancellation,
        [CallerArgumentExpression(nameof(wait))] string? expected = null
    )
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var waiting = wait(ended.Token);
        var exit = _process.WaitForExitAsync(ended.Token);
        await Task.WhenAny(waiting, exit);
        bool exitedFirst = exit.IsCompletedSuccessfully && !waiting.IsCompleted;
        await ended.CancelAsync();
        if (exitedFirst)
        {
            // The abandoned wait ends before the test disposes what it reads.
            await Task.WhenAny(waiting);
            throw await ExitedAsync($"this was reached: {expected}", cancellation);
        }

        await waiting;
    }

    public async Task<int> WaitForExitAsync(CancellationToken cancellation)
    {
        try
        {
            await _process.WaitForExitAsync(cancellation);
            await Task.WhenAll(_drains).WaitAsync(cancellation);
        }
        catch (OperationCanceledException failure) when (cancellation.IsCancellationRequested)
        {
            throw new TimeoutException($"Host did not exit.{Environment.NewLine}{Output}", failure);
        }

        return _process.ExitCode;
    }

    public async Task StopAsync(CancellationToken cancellation)
    {
        await SignalAsync("-TERM", cancellation);
        Assert.True(await WaitForExitAsync(cancellation) == 0, Output);
    }

    public async Task SignalAsync(string name, CancellationToken cancellation)
    {
        if (_process.HasExited)
            throw await ExitedAsync($"the test sent it {name}", cancellation);

        var signal = new ProcessStartInfo("kill") { UseShellExecute = false };
        signal.ArgumentList.Add(name);
        signal.ArgumentList.Add(
            _process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)
        );
        using var sender = Process.Start(signal)!;
        await sender.WaitForExitAsync(cancellation);
        Assert.Equal(0, sender.ExitCode);
    }

    public async Task KillAsync(CancellationToken cancellation)
    {
        if (_process.HasExited)
            throw await ExitedAsync("the test killed it", cancellation);

        _process.Kill(entireProcessTree: true);
        await WaitForExitAsync(cancellation);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
            _process.Kill(entireProcessTree: true);

        // Cleanup has a separate budget even when a proof's deadline was cancelled.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await WaitForExitAsync(cleanup.Token);
        }
        finally
        {
            _process.Dispose();
        }
    }

    // The failure of a test that still needed the host. The exit code and output say why it is gone.
    private async Task<Exception> ExitedAsync(string expected, CancellationToken cancellation)
    {
        await Task.WhenAll(_drains).WaitAsync(cancellation);
        return FailException.ForFailure(
            $"The host exited with code {_process.ExitCode} before {expected}.{Environment.NewLine}{Output}"
        );
    }

    // A launched project runs from its own complete output, which ChildHost.targets copies below
    // the suite's output. The suite's root output belongs to the test runner; there, a missing
    // app-local asset would make startup depend on the installed shared framework patch.
    private static string Application(Assembly executable)
    {
        string name = executable.GetName().Name!;
        string application =
            executable == Assembly.GetEntryAssembly()
                ? executable.Location
                : Path.Combine(AppContext.BaseDirectory, "child-hosts", name, name + ".dll");
        if (!File.Exists(application))
            throw new InvalidOperationException(
                $"'{name}' has no child-host output. Import tests/Support/Processes/ChildHost.targets "
                    + "and mark its ProjectReference ChildHost=\"true\"."
            );

        string directory = Path.GetDirectoryName(application)!;
        using var dependencies = JsonDocument.Parse(
            File.ReadAllBytes(Path.ChangeExtension(application, ".deps.json"))
        );
        string[] missing = dependencies
            .RootElement.GetProperty("targets")
            .EnumerateObject()
            .SelectMany(target => target.Value.EnumerateObject())
            .SelectMany(library => AppLocalAssets(library.Value))
            .Where(path => !File.Exists(Path.Combine(directory, path)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException(
                $"'{application}' lacks app-local assets that its deps.json lists: "
                    + string.Join(", ", missing)
            );

        return application;
    }

    // The relative locations where the host looks for each listed asset beside the application.
    private static IEnumerable<string> AppLocalAssets(JsonElement library)
    {
        foreach (string group in (string[])["runtime", "native"])
        {
            if (library.TryGetProperty(group, out var assets))
            {
                foreach (var asset in assets.EnumerateObject())
                    yield return Path.GetFileName(asset.Name);
            }
        }

        if (library.TryGetProperty("resources", out var resources))
        {
            foreach (var asset in resources.EnumerateObject())
            {
                yield return Path.Combine(
                    asset.Value.GetProperty("locale").GetString()!,
                    Path.GetFileName(asset.Name)
                );
            }
        }

        if (library.TryGetProperty("runtimeTargets", out var targets))
        {
            foreach (var asset in targets.EnumerateObject())
                yield return asset.Name;
        }
    }

    private static string Lines(ConcurrentQueue<string> lines) =>
        string.Concat(lines.Select(line => line + Environment.NewLine));

    private async Task DrainAsync(StreamReader reader, ConcurrentQueue<string> stream)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            foreach (string secret in _secrets)
                line = line.Replace(secret, "[connection redacted]", StringComparison.Ordinal);

            _output.Enqueue(line);
            stream.Enqueue(line);
        }
    }
}
