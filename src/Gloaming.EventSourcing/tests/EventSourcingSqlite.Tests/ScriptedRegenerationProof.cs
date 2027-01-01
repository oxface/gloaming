using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// Regeneration of a stream with damaged state, over a context whose execution strategy is scripted.
public abstract class ScriptedRegenerationProof(SqliteFixture sqlite)
    : RegenerationProof(new SqliteDatabase(sqlite))
{
    protected const int Damaged = 99;
    protected const int Repaired = 15;

    private protected TransactionFaults Faultless() =>
        new(FaultPoint.Begun, Provider.TransientFailure, count: 0);

    private protected async Task<(string Connection, Guid Id)> SeedDamagedAsync()
    {
        var seeded = await SeedAsync(Provider);
        await ExecuteAsync(
            Provider,
            seeded.Connection,
            SetStateSql(Provider, $$"""{"Amount":{{Damaged}}}""")
        );
        return seeded;
    }

    private protected ServiceProvider Scripted(
        string connection,
        StrategyScript script,
        IInterceptor interceptor,
        Action? retrying = null,
        Action<IServiceCollection>? register = null
    )
    {
        var services = Services(connection, interceptor);
        services.ConfigureDbContext<LedgerDatabase>(options =>
            options
                .UseSqlite(provider =>
                    provider.ExecutionStrategy(dependencies => new ScriptedStrategy(
                        dependencies,
                        script
                    ))
                )
                .LogTo(
                    (reported, _) => reported == CoreEventId.ExecutionStrategyRetrying,
                    _ => retrying?.Invoke()
                )
        );

        register?.Invoke(services);
        return services.BuildServiceProvider();
    }
}
