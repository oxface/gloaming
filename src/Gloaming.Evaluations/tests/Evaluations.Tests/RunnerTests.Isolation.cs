using Gloaming.Evaluations;

namespace Gloaming.Evaluations.Tests;

public sealed partial class RunnerTests
{
    [Fact]
    public async Task Attempts_BeyondMaxConcurrency_RunAtMostThatManyAtOnceAndAllFinish()
    {
        var active = 0;
        var maximum = 0;
        var observations = new object();
        var finished = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = Target("bounded", async (input, _, token) =>
        {
            var current = Interlocked.Increment(ref active);
            lock (observations)
                maximum = Math.Max(current, maximum);

            if (current == 2)
                entered.TrySetResult();

            try
            {
                await release.Task.WaitAsync(token);
                return input;
            }
            finally
            {
                Interlocked.Decrement(ref active);
                Interlocked.Increment(ref finished);
            }
        });
        var run = EvaluationRunner.RunAsync(
            Suite(),
            [target],
            new() { Repetitions = 6, MaxConcurrency = 2 },
            cancellationToken: Token
        );
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(2, Volatile.Read(ref active));
        }
        finally
        {
            release.TrySetResult();
        }

        var report = await run;
        Assert.True(report.Passed);
        Assert.Equal(2, maximum);
        Assert.Equal(0, active);
        Assert.Equal(6, finished);
    }

    [Fact]
    public async Task Attempts_UnderTheLargestMaxConcurrency_AllRunAtOnce()
    {
        const int attempts = 65;
        var active = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = Target("unbounded", async (input, _, token) =>
        {
            if (Interlocked.Increment(ref active) == attempts)
                entered.TrySetResult();

            await release.Task.WaitAsync(token);
            return input;
        });
        var run = EvaluationRunner.RunAsync(
            Suite(),
            [target],
            new() { Repetitions = attempts, MaxConcurrency = int.MaxValue },
            cancellationToken: Token
        );
        try
        {
            // A run that is refused ends here with its own error instead of the wait's timeout.
            var first = await Task.WhenAny(entered.Task, run)
                .WaitAsync(TimeSpan.FromSeconds(30), Token);
            await first;
        }
        finally
        {
            release.TrySetResult();
        }

        var report = await run;
        Assert.True(report.Passed);
        Assert.Equal(attempts, active);
    }

    [Fact]
    public async Task SelectionAndMetadata_ChangedDuringAnAttempt_KeepTheirStartingValuesInTheReport()
    {
        var metadata = new Dictionary<string, string> { ["prompt"] = "v1" };
        string[] selected = ["one"];
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = Target("one", async (input, _, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return input;
        }) with { Metadata = metadata };
        // The input factory is the first consumer code an attempt runs, so a runner that read
        // identity any later than before its attempts would report the changed value.
        var suite = Suite() with
        {
            Cases =
            [
                new(
                    "one",
                    () =>
                    {
                        metadata["prompt"] = "changed";
                        return 1;
                    },
                    1
                ),
            ],
        };
        var run = EvaluationRunner.RunAsync(
            suite,
            [target],
            new() { TargetIds = selected },
            cancellationToken: Token
        );
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            selected[0] = "changed";
        }
        finally
        {
            release.TrySetResult();
        }

        var report = await run;
        Assert.True(report.Passed);
        Assert.Equal("v1", report.Targets[0].Metadata["prompt"]);
        Assert.Equal("one", report.Options.TargetIds[0]);
    }

    [Fact]
    public async Task DefaultOutputAndTargetCancellation_WithoutCallerCancellation_AreAPassWithOutputAndAnError()
    {
        var suite = Suite() with { Cases = [new("zero", () => 0, 0)] };
        var report = await EvaluationRunner.RunAsync(
            suite,
            [
                Target("default"),
                Target("cancelled-elsewhere", (_, _, _) => throw new OperationCanceledException()),
            ],
            cancellationToken: Token
        );
        var produced = report.Attempts[0];
        Assert.True(produced.OutputAvailable);
        Assert.Equal(0, produced.Output);
        Assert.Equal(EvaluationStatus.Passed, produced.Status);
        Assert.False(report.Attempts[1].OutputAvailable);
        Assert.Equal(EvaluationStatus.Error, report.Attempts[1].Status);
    }
}
