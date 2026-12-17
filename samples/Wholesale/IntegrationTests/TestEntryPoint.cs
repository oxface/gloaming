using Gloaming.Samples.Wholesale.IntegrationTests.Reactions;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

// Test-owned crash cuts run as child processes of this test project.
internal static class TestEntryPoint
{
    public static async Task<int> Main(string[] args)
    {
        if (args is ["--scenario", var scenario])
        {
            var connection = Environment.GetEnvironmentVariable("WHOLESALE_SCENARIO_CONNECTION")
                ?? throw new InvalidOperationException(
                    "A scenario child needs its disposable database."
                );
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            if (scenario is not ("receipt-before-commit" or "receipt-after-commit"))
                throw new ArgumentException("Unknown test-owned scenario.");

            await CommandReceiptProcess.RunAsync(
                connection,
                scenario == "receipt-after-commit",
                deadline.Token
            );
            return 0;
        }

        // Preserve the installed xUnit/MTP native entry behavior for normal test discovery/execution.
        return args.Any(argument => argument is "--server" or "--internal-msbuild-node")
            ? await Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework.RunAsync(
                args,
                global::Wholesale
                    .IntegrationTests
                    .SelfRegisteredExtensions
                    .AddSelfRegisteredExtensions
            )
            : await Xunit.Runner.InProc.SystemConsole.ConsoleRunner.Run(args);
    }
}
