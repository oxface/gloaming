using Gloaming.Samples.Wholesale.Worker.Maintenance;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

// Protects: the diagnosis of a process test whose child exited before the test was done with it.
public sealed class ChildHostTests
{
    // Without its arguments the command prints its usage to standard error and exits with 64.
    [Theory(Timeout = 60_000)]
    [InlineData("wait")]
    [InlineData("output")]
    [InlineData("signal")]
    [InlineData("kill")]
    public async Task Host_ThatExitedTooEarly_FailsTheNextStepWithItsExitCodeAndOutput(string step)
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = new ChildHost(
            typeof(StockRegeneration).Assembly,
            [],
            "--regenerate-stock"
        );
        if (step is "signal" or "kill")
            await host.WaitForExitAsync(token);

        var failure = await Record.ExceptionAsync(() =>
            step switch
            {
                "wait" => host.WaitWhileRunningAsync(
                    waiting => Task.Delay(TimeSpan.FromSeconds(20), waiting),
                    token
                ),
                "output" => host.WaitForOutputAsync("never printed", token),
                "signal" => host.SignalAsync("-INT", token),
                _ => host.KillAsync(token),
            }
        );

        Assert.NotNull(failure);
        Assert.Contains("code 64", failure.Message, StringComparison.Ordinal);
        Assert.Contains("--regenerate-stock <", failure.Message, StringComparison.Ordinal);
    }
}
