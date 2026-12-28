using Gloaming.StorageVerification.SqlServer.StorageAuthoring;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.StorageVerification.SqlServer.Tests;

// The driver calls of the first read, that of the texts, on a connection without a server. Every read
// of the package goes through the same steps.
public sealed class CancelledReadTests
{
    private static readonly CancelledSqlClient Driver = new();

    [Theory]
    [InlineData(DriverCall.Reader)]
    [InlineData(DriverCall.Read)]
    [InlineData(DriverCall.Close)]
    public async Task Texts_CancelledDuringADriverCall_ThrowTheCallersCancellation(DriverCall at)
    {
        var failure = Driver.Create("cancelled command");
        using var caller = new CancellationTokenSource();
        await using var connection = new CancelledConnection(caller, at, failure, Driver);
        var verification = new SqlServerTableVerification(
            "sample",
            "dbo",
            "sample",
            "CREATE TABLE #expected (id int);",
            "#expected"
        );

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            verification.FindDifferencesAsync(connection, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }
}
