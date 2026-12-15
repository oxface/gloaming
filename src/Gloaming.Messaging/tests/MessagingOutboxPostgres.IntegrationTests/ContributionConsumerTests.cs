using Gloaming.Messaging.ContributionProof;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

[Collection("Messaging PostgreSQL")]
public sealed class ContributionConsumerTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Due = new(2026, 11, 5, 0, 0, 0, TimeSpan.Zero);
    private static readonly ContributionSetKey Key = new(
        "admitted",
        Guid.Parse("00000000-0000-0000-0000-000000000081"),
        Guid.Parse("00000000-0000-0000-0000-000000000082")
    );

    [Theory]
    [InlineData("staged", false)]
    [InlineData("saved", false)]
    [InlineData("committed", true)]
    public async Task ImportCompletionSurvivesOwnProcessDeathWithStableRetainedNotice(
        string phase,
        bool committed
    )
    {
        string connection = await OpenImportWithTwoChunksAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        await using (
            var child = new ChildHost(
                typeof(Application).Assembly,
                new() { ["CONTRIBUTION_CONNECTION"] = connection, ["CONTRIBUTION_PAUSE"] = phase },
                "arrive",
                Key.ScopeKey,
                Key.WorkId.ToString(),
                Key.GenerationId.ToString(),
                "chunk-3",
                "30"
            )
        )
        {
            await child.WaitForOutputAsync("PAUSED:" + phase, deadline.Token);
            await child.KillAsync(deadline.Token);
        }

        await using (var read = Imports(connection))
        {
            Assert.Equal(
                committed ? ContributionSetState.Completed : ContributionSetState.Open,
                (await read.Set<ContributionSetRecord>().SingleAsync(Token)).State
            );
            Assert.Equal(committed ? 3 : 2, await read.Set<ContributionRecord>().CountAsync(Token));
            Assert.Equal(
                committed ? 1 : 0,
                await read.Set<OutboxMessageRecord>().CountAsync(Token)
            );
            Assert.Equal(
                committed ? DueIntentState.Cancelled : DueIntentState.Pending,
                (await read.Set<DueIntentRecord>().SingleAsync(Token)).State
            );
        }

        Assert.Equal(
            committed ? ContributionResult.Duplicate : ContributionResult.Completed,
            await ReceiveImportAsync(connection, "chunk-3", 30)
        );
        Assert.True(
            await WriteImportAsync(connection, database =>
                Importing.ApplyReadyAsync(database, Key, Token)
            )
        );
        await using var recovered = Imports(connection);
        Assert.Equal(60, (await recovered.Set<ImportBatch>().SingleAsync(Token)).Rows);
        Assert.Equal(1, await recovered.Set<OutboxMessageRecord>().CountAsync(Token));
    }

    [Theory]
    [InlineData("saved", false)]
    [InlineData("committed", true)]
    public async Task TimeoutProcessRecoveryKeepsConsumerExpirySeparateFromTechnicalClosure(
        string phase,
        bool committed
    )
    {
        string connection = await OpenImportWithTwoChunksAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        await using (
            var child = new ChildHost(
                typeof(Application).Assembly,
                new() { ["CONTRIBUTION_CONNECTION"] = connection, ["CONTRIBUTION_PAUSE"] = phase },
                "timeout",
                Key.ScopeKey,
                Key.WorkId.ToString(),
                Key.GenerationId.ToString(),
                Due.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
            )
        )
        {
            await child.WaitForOutputAsync("PAUSED:" + phase, deadline.Token);
            await child.KillAsync(deadline.Token);
        }

        Assert.Equal(
            committed
                ? ContributionTimeoutResult.AlreadyTimedOut
                : ContributionTimeoutResult.TimedOut,
            await WriteImportAsync(connection, database =>
                Importing.TimeoutAsync(database, Key, Due, Token)
            )
        );
        await using (var before = Imports(connection))
            Assert.Equal(
                ImportState.Collecting,
                (await before.Set<ImportBatch>().SingleAsync(Token)).State
            );

        Assert.True(
            await WriteImportAsync(connection, database =>
                Importing.ApplyExpiredAsync(database, Key, Token)
            )
        );
        Assert.False(
            await WriteImportAsync(connection, database =>
                Importing.ApplyExpiredAsync(database, Key, Token)
            )
        );
        await using var read = Imports(connection);
        Assert.Equal(ImportState.Expired, (await read.Set<ImportBatch>().SingleAsync(Token)).State);
        Assert.Equal(2, await read.Set<ContributionRecord>().CountAsync(Token));
        Assert.Equal(
            "imports.results-late",
            (await read.Set<OutboxMessageRecord>().SingleAsync(Token)).MessageName
        );
    }

    private async Task<string> OpenImportWithTwoChunksAsync()
    {
        string connection = await SetupAsync();
        await WriteImportAsync(connection, database =>
        {
            Importing.Open(database, Key, Due);
            return Task.FromResult(true);
        });
        await ReceiveImportAsync(connection, "chunk-1", 10);
        await ReceiveImportAsync(connection, "chunk-2", 20);
        return connection;
    }

    private async Task<string> SetupAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var imports = Imports(connection);
        await imports.Database.EnsureCreatedAsync(Token);
        return connection;
    }

    private static ImportDatabase Imports(string connection) => ImportDatabase.Open(connection);

    private static Task<ContributionResult> ReceiveImportAsync(
        string connection,
        string chunk,
        int rows
    ) =>
        WriteImportAsync(connection, database =>
            Importing.ReceiveAsync(database, Key, chunk, rows, Token)
        );

    private static async Task<T> WriteImportAsync<T>(
        string connection,
        Func<ImportDatabase, Task<T>> operation
    )
    {
        await using var database = Imports(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        T result = await operation(database);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return result;
    }
}
