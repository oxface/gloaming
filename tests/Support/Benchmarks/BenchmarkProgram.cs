using System.Reflection;
using BenchmarkDotNet.Running;

namespace Gloaming.Tests.Infrastructure;

// Shared entry point for the BenchmarkDotNet console suites; each suite passes its own assembly.
public static class BenchmarkProgram
{
    public static int Run(Assembly benchmarks, string[] args)
    {
        var summaries = BenchmarkSwitcher.FromAssembly(benchmarks).Run(args).ToArray();
        if (args.Any(argument => argument is "--list" or "--help" or "--version"))
            return 0;

        return
            summaries.Length > 0
            && summaries.All(summary =>
                !summary.HasCriticalValidationErrors
                && summary.Reports.Length > 0
                && summary.Reports.All(report =>
                    report.Success && report.ResultStatistics is not null
                )
            )
            ? 0
            : 1;
    }
}
