using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EntityFrameworkCore.SqlServer.IntegrationTests;

// Every exception that EF on SqlClient was seen to throw for a statement that the caller cancelled,
// and the one that ends EF's retries; outermost first. They are constructed, because the moment of the
// cancellation decides which one a server gives.
public sealed class SqlClientCancellationTests
{
    [Theory]
    [InlineData("SqlException 0")]
    [InlineData("SqlException 3980")]
    [InlineData("DbUpdateException", "SqlException 0")]
    [InlineData("DbUpdateException", "InvalidOperationException")]
    [InlineData("InvalidOperationException", "SqlException 3980")]
    [InlineData("InvalidOperationException", "DbUpdateException", "SqlException 0")]
    [InlineData("RetryLimitExceededException", "SqlException 0")]
    [InlineData("InvalidOperationException")]
    [InlineData("no token")]
    public async Task CancelledStatement_ReportedAsAnotherException_ThrowsTheCallersCancellation(
        params string[] chain
    )
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        var reported = chain
            .Reverse()
            .Aggregate((Exception?)null, (inner, name) => Create(name, inner))!;

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            CallerCancellation.AwaitAndTranslateAsync(
                Task.FromException<int>(reported),
                caller.Token
            )
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(reported, cancelled.InnerException);
    }

    private static Exception Create(string name, Exception? inner) =>
        (name, inner) switch
        {
            ("DbUpdateException", _) => new DbUpdateException("The save failed.", inner),
            ("InvalidOperationException", not null) => new InvalidOperationException(
                "Consider enabling transient error resiliency.",
                inner
            ),
            ("RetryLimitExceededException", _) => new RetryLimitExceededException(
                "The retries were used up.",
                inner!
            ),
            _ => SqlClientCancellation.Create(name),
        };
}
