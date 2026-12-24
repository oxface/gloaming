using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.OutboxPostgres.IntegrationTests.OutboxProof;

namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

internal static class OutboxRecoveryProof
{
    internal sealed class Policy(Func<OutboxFailure, FailureDecision> decide)
        : IOutboxFailurePolicy<OutboxConsumer>
    {
        public FailureDecision Decide(OutboxFailure failure) => decide(failure);
    }

    internal static readonly Policy Stop = new(_ => new FailureDecision.DeadLetter("review"));

    internal static async Task<OutboxRow> ReadAsync(string connection, Guid id)
    {
        await using var database = Context(connection);
        return await database
            .Set<OutboxRow>()
            .AsNoTracking()
            .SingleAsync(row => row.MessageId == id, Token);
    }

    internal static async Task<T> StoreAsync<T>(
        string connection,
        Func<CommittedOutboxDeadLetters<OutboxConsumer>, Task<T>> call
    )
    {
        var services = new ServiceCollection();
        services.AddDbContext<OutboxConsumer>(options => options.UseNpgsql(connection));
        services.AddPostgresOutboxDeadLetters<OutboxConsumer>(Table);
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        await using var scope = provider.CreateAsyncScope();
        return await call(scope.ServiceProvider.OutboxDeadLetters<OutboxConsumer>());
    }

    internal static async Task FailAsync(
        string connection,
        IOutboxFailurePolicy<OutboxConsumer>? policy = null,
        RecordingPublisher? publisher = null
    )
    {
        publisher ??= new()
        {
            OnPublish = (_, _) => throw new IOException("publication observation"),
        };
        await using var database = Context(connection);
        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await RegisteredDispatcher
                .Create(
                    database,
                    publisher,
                    new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero },
                    failurePolicy: policy
                )
                .DispatchNextAsync(Token)
        );
    }

    internal static async Task<bool> ScalarAsync(string connection, string sql)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(sql, database);
        return await command.ExecuteScalarAsync(Token) is true;
    }

    internal static async Task WaitAsync(string connection, string observedCondition)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        while (!await ScalarAsync(connection, observedCondition))
            await Task.Delay(10, deadline.Token);
    }
}
