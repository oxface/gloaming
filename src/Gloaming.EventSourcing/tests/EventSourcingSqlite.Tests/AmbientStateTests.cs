using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// An application can keep its tenant in an AsyncLocal that the scope factory or the construction of a
// service sets. Every piece of its code that the scope serves then reads that value, and no other.
public sealed class AmbientStateTests(SqliteFixture sqlite) : ScriptedRegenerationProof(sqlite)
{
    private const string Caller = "caller";

    private static readonly AsyncLocal<string?> Tenant = new();
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    private readonly SqliteFeedHarness _harness = new(sqlite);

    public enum Operation
    {
        Regeneration = 1,
        Turn = 2,
        Activation = 3,
    }

    public enum Setter
    {
        Factory = 1,
        Context = 2,
        Rebuilder = 3,
    }

    public static TheoryData<Operation, Setter> Setters =>
        new()
        {
            { Operation.Regeneration, Setter.Factory },
            { Operation.Regeneration, Setter.Context },
            { Operation.Regeneration, Setter.Rebuilder },
            { Operation.Turn, Setter.Factory },
            { Operation.Turn, Setter.Context },
            { Operation.Activation, Setter.Factory },
            { Operation.Activation, Setter.Context },
        };

    [Theory]
    [MemberData(nameof(Setters))]
    public async Task AmbientValue_OfAScope_ReachesTheOperationTheCommitAndTheDisposals(
        Operation operation,
        Setter setter
    )
    {
        var seen = await RunAsync(operation, setter, retries: false);

        Assert.Equal([$"created: {Caller}", .. Committed(operation, "scope 1")], seen);
    }

    // The strategy's scope surrounds the attempts, so what it set is where each of them starts.
    [Theory]
    [MemberData(nameof(Setters))]
    public async Task AmbientValue_OfAnAttempt_ReachesAllOfThatAttemptAndNothingAfterIt(
        Operation operation,
        Setter setter
    )
    {
        string strategy = setter == Setter.Rebuilder ? Caller : "scope 1";

        var seen = await RunAsync(operation, setter, retries: true, failures: 1);

        Assert.Equal(
            [
                $"created: {Caller}",
                $"created: {strategy}",
                .. Failed(operation, "scope 2"),
                $"created: {strategy}",
                .. Committed(operation, "scope 3"),
                $"scope disposed: {strategy}",
            ],
            seen
        );
    }

    [Theory]
    [MemberData(nameof(Setters))]
    public async Task AmbientValue_OfAFailedCallWithoutRetries_ReachesTheDisposals(
        Operation operation,
        Setter setter
    )
    {
        var seen = await RunAsync(operation, setter, retries: false, failures: 1);

        Assert.Equal([$"created: {Caller}", .. Failed(operation, "scope 1")], seen);
    }

    [Theory]
    [MemberData(nameof(Setters))]
    public async Task AmbientValue_OfAFailedConstruction_ReachesTheDisposalOfTheScope(
        Operation operation,
        Setter setter
    )
    {
        var seen = await RunAsync(operation, setter, retries: false, constructionFails: true);

        Assert.Equal([$"created: {Caller}", "scope disposed: scope 1"], seen);
    }

    private static string[] Committed(Operation operation, string value) =>
        [
            .. Started(operation, value),
            $"committing: {value}",
            $"committed: {value}",
            $"transaction disposed: {value}",
            $"scope disposed: {value}",
        ];

    // An activation runs no code of the application's inside its transaction, so its begin fails.
    private static string[] Failed(Operation operation, string value) =>
        operation == Operation.Activation
            ? [$"begin: {value}", $"scope disposed: {value}"]
            :
            [
                .. Started(operation, value),
                $"transaction disposed: {value}",
                $"scope disposed: {value}",
            ];

    private static string[] Started(Operation operation, string value) =>
        operation == Operation.Activation
            ? [$"begin: {value}"]
            : [$"begin: {value}", $"operation: {value}"];

    // Returns what each place saw, in order. The caller's own value is the same after the call.
    private async Task<List<string>> RunAsync(
        Operation operation,
        Setter setter,
        bool retries,
        int failures = 0,
        bool constructionFails = false
    )
    {
        var observation = new Observation(operation, setter, failures, constructionFails);
        // EF runs each begin in the strategy too, whatever the strategy says of itself.
        var script = new StrategyScript
        {
            Repeats = _ => retries,
            RetriesOnFailure = () => retries,
        };
        var call =
            operation == Operation.Regeneration
                ? await RegenerationAsync(observation, script)
                : await ProjectionAsync(observation, script);
        Tenant.Value = Caller;

        var thrown = await Record.ExceptionAsync(call);

        Assert.Equal(Caller, Tenant.Value);
        if (constructionFails || (failures > 0 && !retries))
            Assert.IsType<IOException>(thrown);
        else
            Assert.Null(thrown);

        return observation.Seen;
    }

    private async Task<Func<Task>> RegenerationAsync(Observation observation, StrategyScript script)
    {
        var (connection, id) = await SeedDamagedAsync();
        var container = Scripted(connection, script, observation, register: services =>
        {
            Observe<LedgerDatabase>(services, observation);
            services.AddScoped<IAggregateRebuilder<Ledger>>(scope =>
            {
                observation.Construct(Setter.Rebuilder);
                var rebuilder = ActivatorUtilities.CreateInstance<LedgerRebuilder>(scope);
                return new DelegateRebuilder(
                    (stream, token) =>
                    {
                        observation.Operate();
                        return rebuilder.RebuildAsync(stream, token);
                    }
                );
            });
        });
        var regenerator = new AggregateRegenerator<Ledger, LedgerDatabase>(
            new ObservedScopes(container.GetRequiredService<IServiceScopeFactory>(), observation)
        );

        return async () =>
        {
            await using (container)
            {
                var result = await regenerator.RegenerateAsync(id, new(), Token);
                Assert.Equal(AggregateRegenerationStatus.Completed, result.Status);
            }
        };
    }

    private async Task<Func<Task>> ProjectionAsync(Observation observation, StrategyScript script)
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        if (observation.Operation == Operation.Activation)
        {
            await using var plain = _harness.Services(connection);
            await _harness
                .Runner(plain)
                .ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);
        }

        var services = new ServiceCollection().AddDbContext<Views>(options =>
            options
                .UseSqlite(connection, provider =>
                    provider.ExecutionStrategy(dependencies => new ScriptedStrategy(
                        dependencies,
                        script
                    ))
                )
                .AddInterceptors(observation)
        );
        Observe<Views>(services, observation);
        var container = services.BuildServiceProvider();
        var runner = new ProjectionRunner<Views>(
            new ObservedScopes(container.GetRequiredService<IServiceScopeFactory>(), observation),
            _harness.Feed
        );

        return async () =>
        {
            await using (container)
            {
                if (observation.Operation == Operation.Activation)
                {
                    var activated = await runner.ActivateAsync("ledger", "v1", null, Token);
                    Assert.Equal(ActivationStatus.Activated, activated.Status);
                    return;
                }

                var turn = await runner.ProjectNextAsync(
                    Ledger(),
                    new ObservedProjection(observation),
                    Limits,
                    Token
                );
                Assert.Equal(ProjectionTurnStatus.Applied, turn.Status);
            }
        };
    }

    private static void Observe<TContext>(IServiceCollection services, Observation observation)
        where TContext : DbContext
    {
        services.ConfigureDbContext<TContext>(options =>
            options.LogTo(
                (reported, _) => reported == RelationalEventId.TransactionDisposed,
                _ => observation.See("transaction disposed")
            )
        );
        services.AddScoped(_ => new ObservedDisposal(observation));
        services.AddScoped<TContext>(scope =>
        {
            observation.Construct(Setter.Context);
            return ActivatorUtilities.CreateInstance<TContext>(scope);
        });
    }

    private sealed class Observation(
        Operation operation,
        Setter setter,
        int failures,
        bool constructionFails
    ) : DbTransactionInterceptor
    {
        private int _failures = failures;
        private int _scopes;

        public Operation Operation => operation;

        public List<string> Seen { get; } = [];

        public void See(string place) => Seen.Add($"{place}: {Tenant.Value}");

        public void Create()
        {
            See("created");
            _scopes++;
            if (setter == Setter.Factory)
                Tenant.Value = $"scope {_scopes}";
        }

        // The factory's value is set already, so that a failure has one to show.
        public void Construct(Setter constructed)
        {
            if (setter == constructed)
                Tenant.Value = $"scope {_scopes}";

            if (constructionFails && (setter == constructed || setter == Setter.Factory))
                throw new IOException("refused");
        }

        public void Operate()
        {
            See("operation");
            // What the operation sets ends with it.
            Tenant.Value = "operation";
            Fail();
        }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default
        )
        {
            See("begin");
            if (operation == Operation.Activation)
                Fail();

            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            See("committing");
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            See("committed");
            return Task.CompletedTask;
        }

        private void Fail()
        {
            if (_failures-- > 0)
                throw new IOException("refused");
        }
    }

    private sealed class ObservedScopes(IServiceScopeFactory scopes, Observation observation)
        : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            observation.Create();
            var scope = scopes.CreateScope();
            // The first service of the scope, so its last disposal.
            scope.ServiceProvider.GetRequiredService<ObservedDisposal>();
            return scope;
        }
    }

    private sealed class ObservedDisposal(Observation observation) : IDisposable
    {
        public void Dispose() => observation.See("scope disposed");
    }

    private sealed class ObservedProjection(Observation observation) : IProjection<Views>
    {
        public Task ApplyAsync(
            Views database,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        )
        {
            observation.Operate();
            return LedgerProjection.ApplyAsync(database, generation, page, cancellationToken);
        }
    }
}
