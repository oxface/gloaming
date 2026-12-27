using System.Text.Json;
using Gloaming.Evaluations;
using Gloaming.Samples.WorkflowEvaluationDemo;
using Microsoft.Extensions.AI.Evaluation;
using Microsoft.Extensions.Time.Testing;

namespace Gloaming.Evaluations.Tests;

public sealed partial class RunnerTests
{
    [Fact]
    public async Task SampleTargets_OnTheSameCases_PassAndProduceATypedReport()
    {
        var report = await DocumentEvaluations.RunAsync(
            new()
            {
                MaxModelCalls = 2,
                MaxConcurrency = 3,
                BaselineTargetId = "rules",
            },
            cancellationToken: Token
        );
        Assert.True(report.Passed);
        Assert.Equal(6, report.Attempts.Count);
        Assert.Equal(2, report.ModelCalls);
        Assert.Equal(4, report.Comparisons.Count);
        Assert.All(report.Comparisons, x => Assert.Equal(0, x.NumericDeltas["TitleLength"]));
        Assert.All(report.Attempts.Where(x => x.TargetId == "rules"), x =>
            Assert.False(x.Artifacts.ContainsKey("conversation"))
        );
        Assert.All(report.Attempts.Where(x => x.TargetId == "agent"), x =>
            Assert.True(x.Artifacts.ContainsKey("conversation"))
        );
        await using var output = new MemoryStream();
        await report.WriteJsonAsync(output, cancellationToken: Token);
        output.Position = 0;
        var restored = await JsonSerializer.DeserializeAsync<EvaluationReport<DocumentOutcome>>(
            output,
            JsonSerializerOptions.Web,
            cancellationToken: Token
        );
        Assert.NotNull(restored);
        Assert.True(restored.Passed);
        Assert.Equal("titles-v1", restored.DatasetVersion);
        Assert.Contains(restored.Targets, x =>
            x.Id == "agent" && x.Metadata["prompt"] == "normalize-v1"
        );
        Assert.IsType<BooleanMetric>(restored.Attempts[0].Metrics.Metrics["ExactTitle"]);
        Assert.NotNull(restored.Attempts[0].Output);

        var directory = Path.Combine(
            Path.GetTempPath(),
            "gloaming-eval-report-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        try
        {
            await DocumentEvaluations.WriteNativeReportsAsync(report, directory);
            Assert.True(File.Exists(Path.Combine(directory, "agent-report.html")));
            Assert.Contains(
                "documents.normalize-title",
                await File.ReadAllTextAsync(Path.Combine(directory, "agent-report.json"), Token)
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Report_WithSelectionRepetitionsAndBaseline_HoldsOnlySelectedAttemptsAndNoWrongDelta()
    {
        var suite = Suite() with
        {
            Cases = [new("one", () => 1, 1, ["regression"]), new("two", () => 2, 2, ["other"])],
        };
        var report = await EvaluationRunner.RunAsync(
            suite,
            [
                Target("baseline"),
                Target("candidate", (value, _, _) => new(value + 1)),
                Target("excluded"),
            ],
            new()
            {
                CaseIds = ["one", "two"],
                Tags = ["regression"],
                TargetIds = ["candidate", "baseline"],
                Repetitions = 2,
                BaselineTargetId = "baseline",
            },
            cancellationToken: Token
        );
        Assert.Equal(4, report.Attempts.Count);
        Assert.All(report.Attempts, x => Assert.Equal("one", x.CaseId));
        Assert.Equal(
            [1, 2],
            report.Attempts.Where(x => x.TargetId == "candidate").Select(x => x.Repetition)
        );
        Assert.Equal(2, report.Comparisons.Count);
        Assert.All(report.Comparisons, x =>
        {
            Assert.Equal(EvaluationStatus.Passed, x.BaselineStatus);
            Assert.Equal(EvaluationStatus.Failed, x.TargetStatus);
            Assert.Equal(1, x.NumericDeltas["Value"]);
        });
        Assert.False(report.Passed);
    }

    [Fact]
    public void CaseTags_OmittedOrNull_AreEmpty()
    {
        Assert.Empty(new EvaluationCase<int, int>("one", () => 1, 1).Tags);
        Assert.Empty(new EvaluationCase<int, int>("one", () => 1, 1, null).Tags);
    }

    [Fact]
    public async Task MutableInput_AcrossAttempts_IsCreatedAfreshForEach()
    {
        var creates = 0;
        var suite = new EvaluationSuite<List<int>, int>(
            "mutable",
            "v1",
            [
                new(
                    "one",
                    () =>
                    {
                        Interlocked.Increment(ref creates);
                        return [1];
                    },
                    2
                ),
            ],
            [
                new InlineCheck<List<int>, int>("size", "v1", ["Size"], (observation, _, _) =>
                    Metrics(Boolean("Size", observation.Actual == observation.Expected))
                ),
            ]
        );
        ValueTask<int> Execute(List<int> input, EvaluationExecution _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            input.Add(2);
            return new(input.Count);
        }
        var report = await EvaluationRunner.RunAsync(
            suite,
            [
                new InlineTarget<List<int>, int>(
                    "a",
                    "v1",
                    EvaluationExecutionKind.Deterministic,
                    Execute
                ),
                new InlineTarget<List<int>, int>(
                    "b",
                    "v1",
                    EvaluationExecutionKind.Deterministic,
                    Execute
                ),
            ],
            new() { MaxConcurrency = 4, Repetitions = 2 },
            cancellationToken: Token
        );
        Assert.True(report.Passed);
        Assert.Equal(4, creates);
    }

    // The gate's rules are proven directly in EvaluationGateTests. These two cases prove that the
    // runner judges every check's declared metric names, not only those a check returned.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Attempt_WithTwoChecks_PassesOnlyIfEveryDeclaredMetricIsReturned(
        bool secondCheckReturns
    )
    {
        var suite = Suite() with
        {
            Checks =
            [
                new InlineCheck<int, int>("exact", "v1", ["Exact"], (_, _, _) =>
                    Metrics(Boolean("Exact", true))
                ),
                new InlineCheck<int, int>("label", "v1", ["Label"], (_, _, _) =>
                    secondCheckReturns ? Metrics(Boolean("Label", true)) : Metrics()
                ),
            ],
        };
        var report = await EvaluationRunner.RunAsync(
            suite,
            [Target("target")],
            cancellationToken: Token
        );

        Assert.Equal(
            secondCheckReturns ? EvaluationStatus.Passed : EvaluationStatus.Failed,
            Assert.Single(report.Attempts).Status
        );
        Assert.Equal(secondCheckReturns, report.Passed);
    }

    [Fact]
    public async Task RunSetup_Invalid_IsRejectedWithoutExecutingATarget()
    {
        var calls = 0;
        var target = Target("one", (value, _, _) =>
        {
            calls++;
            return new(value);
        });
        foreach (
            var options in new EvaluationRunOptions[]
            {
                new() { BaselineTargetId = "missing" },
                new() { Tags = ["missing"] },
                new() { Repetitions = 2, MaxOperations = 1 },
            }
        )
            await Assert.ThrowsAsync<ArgumentException>(() =>
                EvaluationRunner.RunAsync(Suite(), [target], options, cancellationToken: Token)
            );

        var duplicate = Suite() with { Checks = [Contract(), Contract() with { Id = "other" }] };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            EvaluationRunner.RunAsync(duplicate, [target], cancellationToken: Token)
        );
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            EvaluationRunner.RunAsync(
                Suite(),
                [target with { Metadata = null! }],
                cancellationToken: Token
            )
        );
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("blank-tag", $"options.{nameof(EvaluationRunOptions.Tags)}", null)]
    [InlineData("repeated-selection", $"options.{nameof(EvaluationRunOptions.CaseIds)}", "'one'")]
    [InlineData("unknown-case", $"options.{nameof(EvaluationRunOptions.CaseIds)}", "'absent'")]
    [InlineData("unknown-target", $"options.{nameof(EvaluationRunOptions.TargetIds)}", "'absent'")]
    public async Task RunSetup_WithAnInvalidName_IsRejectedNamingIt(
        string name,
        string parameter,
        string? named
    )
    {
        var options = name switch
        {
            "blank-tag" => new EvaluationRunOptions { Tags = [" "] },
            "repeated-selection" => new() { CaseIds = ["one", "one"] },
            "unknown-case" => new() { CaseIds = ["absent"] },
            _ => new() { TargetIds = ["absent"] },
        };

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            EvaluationRunner.RunAsync(Suite(), [Target("one")], options, cancellationToken: Token)
        );

        Assert.Equal(parameter, error.ParamName);
        if (named is not null)
            Assert.Contains(named, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("no-cases", $"suite.{nameof(EvaluationSuite<int, int>.Cases)}")]
    [InlineData("no-tagged-case", $"options.{nameof(EvaluationRunOptions.Tags)}")]
    [InlineData("no-targets", "targets")]
    [InlineData("no-checks", $"suite.{nameof(EvaluationSuite<int, int>.Checks)}")]
    [InlineData("only-judges", $"options.{nameof(EvaluationRunOptions.IncludeJudges)}")]
    [InlineData("unselected-baseline", $"options.{nameof(EvaluationRunOptions.BaselineTargetId)}")]
    [InlineData("oversized-matrix", $"options.{nameof(EvaluationRunOptions.MaxOperations)}")]
    [InlineData("zero-concurrency", $"options.{nameof(EvaluationRunOptions.MaxConcurrency)}")]
    [InlineData("excess-concurrency", $"options.{nameof(EvaluationRunOptions.MaxConcurrency)}")]
    [InlineData("zero-timeout", $"options.{nameof(EvaluationRunOptions.AttemptTimeout)}")]
    [InlineData("excess-timeout", $"options.{nameof(EvaluationRunOptions.AttemptTimeout)}")]
    public async Task RunSetup_WithOneInvalidInput_IsRejectedNamingIt(string name, string parameter)
    {
        var suite = name switch
        {
            "no-cases" => Suite() with { Cases = [] },
            "no-checks" => Suite() with { Checks = [] },
            "only-judges" => Suite() with { Checks = [Contract() with { IsJudge = true }] },
            _ => Suite(),
        };
        var options = name switch
        {
            "no-tagged-case" => new EvaluationRunOptions { Tags = ["missing"] },
            "unselected-baseline" => new() { BaselineTargetId = "missing" },
            "oversized-matrix" => new() { Repetitions = 2, MaxOperations = 1 },
            "zero-concurrency" => new() { MaxConcurrency = 0 },
            "excess-concurrency" => new() { MaxConcurrency = 65 },
            "zero-timeout" => new() { AttemptTimeout = TimeSpan.Zero },
            "excess-timeout" => new() { AttemptTimeout = TimeSpan.FromMilliseconds(uint.MaxValue) },
            _ => new(),
        };
        var expected =
            name.EndsWith("-concurrency", StringComparison.Ordinal)
            || name.EndsWith("-timeout", StringComparison.Ordinal)
                ? typeof(ArgumentOutOfRangeException)
                : typeof(ArgumentException);

        var error = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            EvaluationRunner.RunAsync(
                suite,
                name == "no-targets" ? [] : [Target("one")],
                options,
                cancellationToken: Token
            )
        );

        Assert.Equal(expected, error.GetType());
        Assert.Equal(parameter, error.ParamName);
    }

    [Fact]
    public async Task TargetException_InOneAttempt_IsReportedWithoutItsMessageAndOthersStillPass()
    {
        var report = await EvaluationRunner.RunAsync(
            Suite(),
            [
                Target("bad", (_, _, _) =>
                    throw new InvalidOperationException("private prompt and credentials")
                ),
                Target("good"),
            ],
            cancellationToken: Token
        );
        var error = Assert.Single(report.Attempts, x => x.TargetId == "bad");
        Assert.Equal(EvaluationStatus.Error, error.Status);
        Assert.False(error.OutputAvailable);
        Assert.Equal(typeof(InvalidOperationException).FullName, error.ErrorType);
        Assert.Equal(
            EvaluationStatus.Passed,
            Assert.Single(report.Attempts, x => x.TargetId == "good").Status
        );
        Assert.DoesNotContain(
            "private prompt",
            JsonSerializer.Serialize(report, JsonSerializerOptions.Web)
        );
    }

    [Fact]
    public async Task TargetException_WithAFailureObserver_ReachesTheObserverAndTheReportKeepsOnlyTheType()
    {
        var failure = new InvalidOperationException("private prompt and credentials");
        var observed = new RecordingObserver();
        var report = await EvaluationRunner.RunAsync(
            Suite(),
            [Target("bad", (_, _, _) => throw failure), Target("good")],
            failureObserver: observed,
            cancellationToken: Token
        );

        var seen = Assert.Single(observed.Failures);
        Assert.Same(failure, seen.Exception);
        Assert.Equal(("one", "bad", 1), (seen.CaseId, seen.TargetId, seen.Repetition));
        Assert.Equal(
            typeof(InvalidOperationException).FullName,
            Assert.Single(report.Attempts, x => x.TargetId == "bad").ErrorType
        );
        using var ledger = new MemoryStream();
        await report.WriteJsonAsync(ledger, cancellationToken: Token);
        Assert.DoesNotContain(
            "private prompt",
            System.Text.Encoding.UTF8.GetString(ledger.ToArray()),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task ObserverException_OnAnAttemptFailure_FailsTheRun()
    {
        var thrown = new InvalidOperationException("observer failure");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EvaluationRunner.RunAsync(
                Suite(),
                [Target("bad", (_, _, _) => throw new FormatException())],
                failureObserver: new ThrowingObserver(thrown),
                cancellationToken: Token
            )
        );

        Assert.Same(thrown, error);
    }

    private sealed class RecordingObserver : IEvaluationFailureObserver
    {
        public List<EvaluationFailure> Failures { get; } = [];

        public void OnFailure(EvaluationFailure failure) => Failures.Add(failure);
    }

    private sealed class ThrowingObserver(Exception thrown) : IEvaluationFailureObserver
    {
        public void OnFailure(EvaluationFailure failure) => throw thrown;
    }

    [Fact]
    public async Task Run_CancelledByTheCaller_StartsNoMoreAttemptsAwaitsCleanupAndReportsAllAsCancelled()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var disposed = false;
        var target = Target("blocked", async (_, _, token) =>
        {
            calls++;
            try
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return 1;
            }
            finally
            {
                await Task.Yield();
                disposed = true;
            }
        });
        var run = EvaluationRunner.RunAsync(
            Suite(),
            [target],
            new() { Repetitions = 3 },
            cancellationToken: cancellation.Token
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await cancellation.CancelAsync();
        var report = await run;
        Assert.True(disposed);
        Assert.Equal(1, calls);
        Assert.Equal(3, report.Attempts.Count);
        Assert.All(report.Attempts, x => Assert.Equal(EvaluationStatus.Cancelled, x.Status));
    }

    [Fact]
    public async Task Attempt_PastItsTimeout_IsCancelledAwaitedAndReportedAsTimedOut()
    {
        var clock = new FakeTimeProvider();
        var start = clock.GetUtcNow();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = false;
        var target = Target("slow", async (_, _, token) =>
        {
            try
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return 1;
            }
            finally
            {
                disposed = true;
            }
        });

        var run = EvaluationRunner.RunAsync(
            Suite(),
            [target],
            new() { AttemptTimeout = TimeSpan.FromHours(1) },
            timeProvider: clock,
            cancellationToken: Token
        );
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        clock.Advance(TimeSpan.FromHours(1));
        var report = await run.WaitAsync(TimeSpan.FromSeconds(5), Token);

        Assert.True(disposed);
        Assert.Equal(EvaluationStatus.TimedOut, Assert.Single(report.Attempts).Status);
        Assert.Equal(start, report.StartedAt);
        Assert.Equal(start.AddHours(1), report.CompletedAt);
    }

    [Theory]
    [InlineData("Other", "Other", "'Other'")]
    [InlineData("Expected", "Renamed", "'Renamed'")]
    public async Task Metric_NotDeclaredByItsCheck_MakesTheAttemptAnErrorNamingIt(
        string key,
        string metric,
        string named
    )
    {
        var suite = Suite() with
        {
            Checks = [new InlineCheck<int, int>("wrong", "v1", ["Expected"], (_, _, _) =>
                {
                    var result = new EvaluationResult();
                    result.Metrics.Add(key, Boolean(metric, true));
                    return new(result);
                })],
        };
        var observed = new RecordingObserver();
        var report = await EvaluationRunner.RunAsync(
            suite,
            [Target("one")],
            failureObserver: observed,
            cancellationToken: Token
        );

        Assert.Equal(EvaluationStatus.Error, Assert.Single(report.Attempts).Status);
        var message = Assert.Single(observed.Failures).Exception.Message;
        Assert.Contains("'wrong'", message, StringComparison.Ordinal);
        Assert.Contains(named, message, StringComparison.Ordinal);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static BooleanMetric Boolean(string name, bool value) =>
        new(name, value)
        {
            Interpretation = new(
                value ? EvaluationRating.Good : EvaluationRating.Unacceptable,
                !value
            ),
        };

    private static ValueTask<EvaluationResult> Metrics(params EvaluationMetric[] metrics) =>
        new(new EvaluationResult(metrics));

    private static EvaluationSuite<int, int> Suite() =>
        new("numbers", "dataset-v1", [new("one", () => 1, 1)], [Contract()]);

    private static InlineCheck<int, int> Contract() =>
        new("contract", "check-v1", ["Exact", "Value"], (observation, _, _) =>
            Metrics(
                Boolean("Exact", observation.Actual == observation.Expected),
                new NumericMetric("Value", observation.Actual)
                {
                    Interpretation = new(EvaluationRating.Good, false),
                }
            )
        );

    private static InlineTarget<int, int> Target(
        string id,
        Func<int, EvaluationExecution, CancellationToken, ValueTask<int>>? execute = null
    ) =>
        new(
            id,
            "implementation-v1",
            EvaluationExecutionKind.Deterministic,
            execute ?? ((input, _, _) => new(input))
        );
}
