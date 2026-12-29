using System.Diagnostics;
using Microsoft.Extensions.AI.Evaluation;

namespace Gloaming.Evaluations;

/// <summary>
/// Runs a suite's cases against targets and scores each attempt with the suite's checks.
/// </summary>
/// <remarks>The wrapped chat clients of all attempts share one budget of calls.</remarks>
public static class EvaluationRunner
{
    // The longest delay that a .NET timer accepts.
    private const uint MaxTimerDelayMilliseconds = uint.MaxValue - 1;

    /// <summary>Runs every planned attempt and returns the report of all of them.</summary>
    /// <remarks>
    /// The run is validated before any input, target or check runs. The target and checks are
    /// always awaited, including their cleanup. An exception from them or from the input factory is
    /// recorded in the report, not thrown. Caller cancellation is recorded too: the report still
    /// lists every planned attempt.
    /// </remarks>
    /// <typeparam name="TInput">The input the targets receive.</typeparam>
    /// <typeparam name="TOutput">The targets' typed output.</typeparam>
    /// <param name="suite">The cases and checks to run.</param>
    /// <param name="targets">The implementations to run each case against.</param>
    /// <param name="options">What to run and its bounds; the defaults when null.</param>
    /// <param name="failureObserver">
    /// Optionally receives the exception that stopped each attempt, which the report records only
    /// by type. Its own exceptions fail the run.
    /// </param>
    /// <param name="timeProvider">
    /// Supplies the report's timestamps and each attempt's deadline; the system provider when null.
    /// </param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The report.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="suite"/> or <paramref name="targets"/> is null, or a required part of the
    /// suite, a target or the options is null.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">A number or the timeout of
    /// <paramref name="options"/> is out of its range.</exception>
    /// <exception cref="ArgumentException">
    /// An ID, a tag or a metric name is blank or repeated; a version, or a key or value of a
    /// target's metadata, is blank; a target's kind is undefined; a check declares no metric; the
    /// options name an unknown case or target; nothing is left to run; the baseline does not run;
    /// or the matrix exceeds <see cref="EvaluationRunOptions.MaxOperations"/>.
    /// </exception>
    public static async Task<EvaluationReport<TOutput>> RunAsync<TInput, TOutput>(
        EvaluationSuite<TInput, TOutput> suite,
        IReadOnlyList<IEvaluationTarget<TInput, TOutput>> targets,
        EvaluationRunOptions? options = null,
        IEvaluationFailureObserver? failureObserver = null,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(suite);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentException.ThrowIfNullOrWhiteSpace(suite.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(suite.DatasetVersion);
        ArgumentNullException.ThrowIfNull(suite.Cases);
        ArgumentNullException.ThrowIfNull(suite.Checks);

        var settings = Snapshot(options ?? new());
        var clock = timeProvider ?? TimeProvider.System;
        var cases = suite
            .Cases.Select(item =>
            {
                ArgumentNullException.ThrowIfNull(item);
                ArgumentNullException.ThrowIfNull(item.CreateInput);

                return item with
                {
                    Tags = Names(item.Tags, "case tag", $"{nameof(suite)}.{nameof(suite.Cases)}"),
                };
            })
            .ToArray();
        // Each target's and check's identity is read once here, so the attempts, the gate and the
        // report all use the values that were validated.
        var variants = targets
            .Select(item =>
            {
                ArgumentNullException.ThrowIfNull(item);

                var version = item.Version;
                var kind = item.Kind;
                var declared = item.Metadata;
                ArgumentException.ThrowIfNullOrWhiteSpace(version);
                ArgumentNullException.ThrowIfNull(declared);
                if (!Enum.IsDefined(kind))
                    throw new ArgumentException("Unknown execution kind.", nameof(targets));

                var metadata = new Dictionary<string, string>(declared, StringComparer.Ordinal);
                foreach (var (key, value) in metadata)
                {
                    ArgumentException.ThrowIfNullOrWhiteSpace(key);
                    ArgumentException.ThrowIfNullOrWhiteSpace(value);
                }

                return new Target<TInput, TOutput>(item, item.Id, version, kind, metadata);
            })
            .ToArray();
        var checks = suite
            .Checks.Select(check =>
            {
                ArgumentNullException.ThrowIfNull(check);

                var version = check.Version;
                ArgumentException.ThrowIfNullOrWhiteSpace(version);

                var names = Names(
                    check.EvaluationMetricNames,
                    "check metric name",
                    $"{nameof(suite)}.{nameof(suite.Checks)}"
                );
                if (names.Length == 0)
                    throw new ArgumentException(
                        "Checks must declare their native metrics.",
                        nameof(suite)
                    );

                return new Check<TInput, TOutput>(check, check.Id, version, names, check.IsJudge);
            })
            .ToArray();
        Names(cases.Select(x => x.Id), "case ID", $"{nameof(suite)}.{nameof(suite.Cases)}");
        Names(variants.Select(x => x.Id), "target ID", nameof(targets));
        Names(checks.Select(x => x.Id), "check ID", $"{nameof(suite)}.{nameof(suite.Checks)}");
        Names(
            checks.SelectMany(x => x.MetricNames),
            "metric name",
            $"{nameof(suite)}.{nameof(suite.Checks)}"
        );
        RequireKnown(
            settings.CaseIds,
            cases.Select(x => x.Id),
            "selected case ID",
            $"{nameof(options)}.{nameof(options.CaseIds)}"
        );
        RequireKnown(
            settings.TargetIds,
            variants.Select(x => x.Id),
            "selected target ID",
            $"{nameof(options)}.{nameof(options.TargetIds)}"
        );

        cases = cases
            .Where(x =>
                (
                    settings.CaseIds.Count == 0
                    || settings.CaseIds.Contains(x.Id, StringComparer.Ordinal)
                ) && settings.Tags.All(tag => x.Tags.Contains(tag, StringComparer.Ordinal))
            )
            .ToArray();
        variants = variants
            .Where(x =>
                settings.TargetIds.Count == 0
                || settings.TargetIds.Contains(x.Id, StringComparer.Ordinal)
            )
            .ToArray();
        checks = checks
            .Where(x => !x.IsJudge || settings.IncludeJudges)
            .OrderBy(x => x.IsJudge)
            .ToArray();
        // Selection IDs are known by now, so only the tags can leave out every case and only the
        // judge setting every check.
        if (cases.Length == 0)
            throw suite.Cases.Count == 0
                ? new ArgumentException(
                    "The suite has no cases.",
                    $"{nameof(suite)}.{nameof(suite.Cases)}"
                )
                : new ArgumentException(
                    "No selected case has every selected tag.",
                    $"{nameof(options)}.{nameof(options.Tags)}"
                );

        if (variants.Length == 0)
            throw new ArgumentException("No targets were given.", nameof(targets));

        if (checks.Length == 0)
            throw suite.Checks.Count == 0
                ? new ArgumentException(
                    "The suite has no checks.",
                    $"{nameof(suite)}.{nameof(suite.Checks)}"
                )
                : new ArgumentException(
                    "Every check is a judge and judges are not included.",
                    $"{nameof(options)}.{nameof(options.IncludeJudges)}"
                );

        if (settings.BaselineTargetId is { } baseline && !variants.Any(x => x.Id == baseline))
            throw new ArgumentException(
                "The baseline must be a selected target.",
                $"{nameof(options)}.{nameof(options.BaselineTargetId)}"
            );

        if (
            checked((long)cases.Length * variants.Length * settings.Repetitions)
            > settings.MaxOperations
        )
            throw new ArgumentException(
                "The selected matrix exceeds MaxOperations.",
                $"{nameof(options)}.{nameof(options.MaxOperations)}"
            );

        var jobs = (
            from item in cases
            from target in variants
            from repetition in Enumerable.Range(1, settings.Repetitions)
            select (Item: item, Target: target, Repetition: repetition)
        ).ToArray();
        var started = clock.GetUtcNow();
        var budget = new EvaluationCallBudget(settings.MaxModelCalls);
        var attempts = new EvaluationAttempt<TOutput>[jobs.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, jobs.Length),
            new ParallelOptions { MaxDegreeOfParallelism = settings.MaxConcurrency },
            async (index, _) =>
            {
                var (item, target, repetition) = jobs[index];
                attempts[index] = await Attempt(
                    item,
                    target,
                    repetition,
                    checks,
                    settings,
                    budget,
                    failureObserver,
                    clock,
                    cancellationToken
                );
            }
        );
        return new(
            Guid.NewGuid().ToString("N"),
            suite.Id,
            suite.DatasetVersion,
            started,
            clock.GetUtcNow(),
            settings,
            variants
                .Select(x => new EvaluationTargetInfo(x.Id, x.Version, x.Kind, x.Metadata))
                .ToArray(),
            checks
                .Select(x => new EvaluationCheckInfo(x.Id, x.Version, x.MetricNames, x.IsJudge))
                .ToArray(),
            attempts,
            Compare(attempts, settings.BaselineTargetId),
            budget.Calls
        );
    }

    private static async Task<EvaluationAttempt<TOutput>> Attempt<TInput, TOutput>(
        EvaluationCase<TInput, TOutput> item,
        Target<TInput, TOutput> target,
        int repetition,
        Check<TInput, TOutput>[] checks,
        EvaluationRunOptions options,
        EvaluationCallBudget budget,
        IEvaluationFailureObserver? failureObserver,
        TimeProvider timeProvider,
        CancellationToken cancellationToken
    )
    {
        using var deadline = new CancellationTokenSource(options.AttemptTimeout, timeProvider);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadline.Token
        );
        var execution = new EvaluationExecution(budget, operation.Token);
        var watch = Stopwatch.StartNew();
        var metrics = new EvaluationResult();
        var outputAvailable = false;
        TOutput? output = default;
        Exception? failure = null;
        try
        {
            operation.Token.ThrowIfCancellationRequested();

            var input = item.CreateInput();
            output = await target.Implementation.ExecuteAsync(input, execution, operation.Token);
            outputAvailable = true;
            operation.Token.ThrowIfCancellationRequested();

            foreach (var check in checks)
            {
                var result = await check.Implementation.EvaluateAsync(
                    new(input, output, item.Expected),
                    execution,
                    operation.Token
                );
                ArgumentNullException.ThrowIfNull(result);

                foreach (var (name, metric) in result.Metrics)
                {
                    if (!check.MetricNames.Contains(name, StringComparer.Ordinal))
                        throw new InvalidOperationException(
                            $"Check '{check.Id}' returned the undeclared metric '{name}'."
                        );

                    if (metric.Name != name)
                        throw new InvalidOperationException(
                            $"Check '{check.Id}' returned the metric '{metric.Name}' under the name '{name}'."
                        );

                    metrics.Metrics.Add(name, metric);
                }

                operation.Token.ThrowIfCancellationRequested();
            }
        }
        catch (Exception error)
        {
            failure = error;
            failureObserver?.OnFailure(new(item.Id, target.Id, repetition, error));
        }

        var status =
            cancellationToken.IsCancellationRequested ? EvaluationStatus.Cancelled
            : deadline.IsCancellationRequested ? EvaluationStatus.TimedOut
            : execution.LimitReached ? EvaluationStatus.CallLimitReached
            : failure is not null ? EvaluationStatus.Error
            : EvaluationGate.Passed(metrics, checks.SelectMany(x => x.MetricNames))
                ? EvaluationStatus.Passed
            : EvaluationStatus.Failed;
        return new(
            item.Id,
            target.Id,
            repetition,
            status,
            outputAvailable,
            output,
            metrics,
            watch.Elapsed,
            execution.ModelCalls,
            failure?.GetType().FullName,
            execution.Artifacts
        );
    }

    private static EvaluationRunOptions Snapshot(EvaluationRunOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Repetitions);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxOperations);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxModelCalls);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxConcurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.AttemptTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            options.AttemptTimeout,
            TimeSpan.FromMilliseconds(MaxTimerDelayMilliseconds)
        );

        if (options.BaselineTargetId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(options.BaselineTargetId);

        return new()
        {
            CaseIds = Names(
                options.CaseIds,
                "selected case ID",
                $"{nameof(options)}.{nameof(options.CaseIds)}"
            ),
            TargetIds = Names(
                options.TargetIds,
                "selected target ID",
                $"{nameof(options)}.{nameof(options.TargetIds)}"
            ),
            Tags = Names(options.Tags, "selected tag", $"{nameof(options)}.{nameof(options.Tags)}"),
            Repetitions = options.Repetitions,
            MaxOperations = options.MaxOperations,
            MaxConcurrency = options.MaxConcurrency,
            AttemptTimeout = options.AttemptTimeout,
            MaxModelCalls = options.MaxModelCalls,
            IncludeJudges = options.IncludeJudges,
            BaselineTargetId = options.BaselineTargetId,
        };
    }

    private static string[] Names(IEnumerable<string> names, string label, string paramName)
    {
        ArgumentNullException.ThrowIfNull(names, paramName);

        var values = names.ToArray();
        if (values.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException($"A {label} is blank.", paramName);

        var repeated = values
            .GroupBy(value => value, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Skip(1).Any());
        if (repeated is not null)
            throw new ArgumentException($"The {label} '{repeated.Key}' is repeated.", paramName);

        return values;
    }

    private static void RequireKnown(
        IEnumerable<string> selected,
        IEnumerable<string> available,
        string label,
        string paramName
    )
    {
        if (selected.Except(available, StringComparer.Ordinal).FirstOrDefault() is { } unknown)
            throw new ArgumentException($"Unknown {label}: '{unknown}'.", paramName);
    }

    private static EvaluationComparison[] Compare<TOutput>(
        EvaluationAttempt<TOutput>[] attempts,
        string? baseline
    )
    {
        if (baseline is null)
            return [];

        var originals = attempts
            .Where(x => x.TargetId == baseline)
            .ToDictionary(x => (x.CaseId, x.Repetition));
        return attempts
            .Where(x => x.TargetId != baseline)
            .Select(candidate =>
            {
                var original = originals[(candidate.CaseId, candidate.Repetition)];
                var deltas = new Dictionary<string, double>(StringComparer.Ordinal);
                if (Scored(original.Status) && Scored(candidate.Status))
                {
                    foreach (var (name, metric) in candidate.Metrics.Metrics)
                    {
                        if (
                            metric is NumericMetric { Value: { } value }
                            && original.Metrics.Metrics.TryGetValue(name, out var other)
                            && other is NumericMetric { Value: { } prior }
                            && double.IsFinite(value - prior)
                        )
                            deltas.Add(name, value - prior);
                    }
                }

                return new EvaluationComparison(
                    candidate.CaseId,
                    candidate.Repetition,
                    baseline,
                    candidate.TargetId,
                    original.Status,
                    candidate.Status,
                    deltas
                );
            })
            .ToArray();
    }

    private static bool Scored(EvaluationStatus status) =>
        status is EvaluationStatus.Passed or EvaluationStatus.Failed;

    private sealed record Target<TInput, TOutput>(
        IEvaluationTarget<TInput, TOutput> Implementation,
        string Id,
        string Version,
        EvaluationExecutionKind Kind,
        IReadOnlyDictionary<string, string> Metadata
    );

    private sealed record Check<TInput, TOutput>(
        IEvaluationCheck<TInput, TOutput> Implementation,
        string Id,
        string Version,
        string[] MetricNames,
        bool IsJudge
    );
}
