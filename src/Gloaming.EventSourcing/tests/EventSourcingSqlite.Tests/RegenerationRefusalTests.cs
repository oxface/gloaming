using System.Text.Json;
using System.Transactions;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// Regenerations that end before their attempt begins a transaction.
public sealed class RegenerationRefusalTests(SqliteFixture sqlite)
    : RegenerationProof(new SqliteDatabase(sqlite))
{
    [Fact]
    public async Task ConcurrencyFailure_FromTheScopeFactory_IsThrownWithoutRetry()
    {
        var (connection, id) = await SeedAsync(Provider);
        var error = new DbUpdateConcurrencyException("Unrelated initializer failure.");
        var native = new SaveObservation(Isolation);
        await using var container = Services(connection, native).BuildServiceProvider();
        int attempts = 0;
        var thrown = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            Executor(container, _ =>
                {
                    attempts++;
                    throw error;
                })
                .RegenerateAsync(id, new() { MaxAttempts = 3 }, cancellationToken: Token)
        );
        Assert.Same(error, thrown);
        Assert.Equal(1, attempts);
        Assert.Empty(native.Contexts);
        await AssertCommittedAsync(Provider, connection, id);
    }

    // A consumer's own rebuilder shares the scope's context with whatever its construction runs.
    [Fact]
    public async Task RebuilderConstruction_ChangingATrackedRow_IsRefusedWithNothingCommitted()
    {
        var (connection, id) = await SeedAsync(Provider);
        var services = Services(connection);
        services.AddScoped<IAggregateRebuilder<Ledger>>(scope =>
        {
            var database = scope.GetRequiredService<LedgerDatabase>();
            database.Set<BalanceRow>().Single().State = JsonSerializer.SerializeToElement(
                new Balance(99)
            );
            return new DelegateRebuilder(
                async (_, cancellationToken) =>
                {
                    await database.SaveChangesAsync(cancellationToken);
                    return new(2, DateTimeOffset.UnixEpoch);
                }
            );
        });
        await using var container = services.BuildServiceProvider();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Executor(container).RegenerateAsync(id, new(), cancellationToken: Token)
        );
        await AssertCommittedAsync(Provider, connection, id);
    }

    [Fact]
    public async Task ScopeInitializationFailure_OnRegeneration_IsThrownWithoutRetry()
    {
        var services = new ServiceCollection();
        services.AddScoped<ScopeProbe>();
        await using var container = services.BuildServiceProvider();
        ScopeProbe? probe = null;
        var error = new InvalidOperationException("Injected scope establishment failure.");
        int attempts = 0;
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Executor(container, scope =>
                {
                    attempts++;
                    probe = scope.GetRequiredService<ScopeProbe>();
                    throw error;
                })
                .RegenerateAsync(Guid.NewGuid(), new() { MaxAttempts = 3 }, Token)
        );
        Assert.Same(error, thrown);
        Assert.Equal(1, attempts);
        Assert.True(Assert.IsType<ScopeProbe>(probe).Disposed);
    }

    [Fact]
    public async Task Cancellation_BeforeTheFirstAttempt_IsThrownWithoutRunningScopeInitialization()
    {
        await using var container = new ServiceCollection().BuildServiceProvider();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Executor(container, _ => throw new InvalidOperationException("Must not run."))
                .RegenerateAsync(Guid.NewGuid(), new(), cancellationToken: cancellation.Token)
        );
    }

    [Fact]
    public async Task AmbientTransaction_OnRegeneration_IsRejectedBeforeScopeInitialization()
    {
        var (connection, id) = await SeedAsync(Provider);
        await using var container = Services(connection).BuildServiceProvider();
        using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Executor(container, _ => throw new IOException("Must not run."))
                .RegenerateAsync(id, new(), cancellationToken: Token)
        );
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(1, -1)]
    [InlineData(1, 4294967295)]
    public async Task RetryOptions_OutOfRange_AreRejectedOnRegeneration(
        int attempts,
        long delayMilliseconds
    )
    {
        await using var container = new ServiceCollection().BuildServiceProvider();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Executor(container)
                .RegenerateAsync(
                    Guid.NewGuid(),
                    new()
                    {
                        MaxAttempts = attempts,
                        RetryDelay = TimeSpan.FromMilliseconds(delayMilliseconds),
                    },
                    cancellationToken: Token
                )
        );
    }

    [Fact]
    public async Task NullOrEmptyArgument_OnConstructionOrRegeneration_IsRejected()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new AggregateRegenerator<Ledger, LedgerDatabase>(null!)
        );
        await using var container = new ServiceCollection().BuildServiceProvider();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Executor(container).RegenerateAsync(Guid.Empty, new(), cancellationToken: Token)
        );
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            Executor(container).RegenerateAsync(Guid.NewGuid(), null!, cancellationToken: Token)
        );
    }

    private sealed class ScopeProbe : IDisposable
    {
        internal bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }
}
