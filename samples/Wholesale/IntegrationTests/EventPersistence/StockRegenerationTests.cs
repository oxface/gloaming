using System.Data.Common;
using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;
using Gloaming.Samples.Wholesale.Worker;
using Gloaming.Samples.Wholesale.Worker.Maintenance;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.EventPersistence;

// Composes: EventSourcing regeneration, Events serialization and Tenancy.
// Protects: the stock-regeneration command's outcomes.
public sealed class StockRegenerationTests(PostgreSqlFixture postgres)
{
    private const string Owner = "regeneration-owner";
    private static readonly Guid Id = Guid.Parse("e5330000-0000-0000-0000-000000000001");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StateRow_MissingOrUnreadable_IsRegeneratedTwiceWithoutChangingAnyEvent(
        bool missing
    )
    {
        string connection = await SeedAsync();
        string facts = await FactsAsync(connection);
        await Sql.ExecuteAsync(
            connection,
            missing
                ? "DELETE FROM inventory.stock_position_current"
                : "UPDATE inventory.stock_position_current SET state = '[]'::jsonb",
            Token
        );
        await using var provider = Maintenance(connection);
        await using (var scope = provider.CreateAsyncScope())
        {
            Assert.Null(scope.ServiceProvider.GetService<IStockPositionCommands>());
            Assert.Null(scope.ServiceProvider.GetService<IStockPositionQueries>());
        }

        using var output = new StringWriter();
        Assert.Equal(0, await RunAsync(provider, output));
        Assert.Equal("completed", Outcome(output));
        Assert.Equal(1, Report(output).GetProperty("attempts").GetInt32());
        Assert.Equal(3, Report(output).GetProperty("version").GetInt64());
        string stamp = await Sql.ScalarAsync<string>(
            connection,
            "SELECT concurrency_stamp::text FROM inventory.event_streams",
            Token
        );
        Assert.Equal(0, await RunAsync(provider, new StringWriter()));
        Assert.NotEqual(
            stamp,
            await Sql.ScalarAsync<string>(
                connection,
                "SELECT concurrency_stamp::text FROM inventory.event_streams",
                Token
            )
        );
        Assert.Equal(facts, await FactsAsync(connection));
        Assert.Equal((3L, 5m), await ReadAsync(connection));

        await ReceiveAsync(connection);
        Assert.Equal((4L, 6m), await ReadAsync(connection));
    }

    // The executor's NotFound outcome is proven by the library's RegenerationBehaviour; this case
    // proves that the sample's Organization filter hides another Organization's stream.
    [Fact]
    public async Task Stream_OfAnotherOrganization_IsReportedNotFoundAndLeftUnchanged()
    {
        string connection = await SeedAsync();
        string facts = await FactsAsync(connection);
        string stamp = await Sql.ScalarAsync<string>(
            connection,
            "SELECT concurrency_stamp::text FROM inventory.event_streams",
            Token
        );
        await using var provider = Maintenance(connection);
        using var output = new StringWriter();
        Assert.Equal(
            2,
            await StockRegeneration.RunAsync(
                provider.GetRequiredService<IServiceScopeFactory>(),
                "another-owner",
                Id,
                output,
                Token
            )
        );
        Assert.Equal("not-found", Outcome(output));
        Assert.Equal(facts, await FactsAsync(connection));
        Assert.Equal(
            stamp,
            await Sql.ScalarAsync<string>(
                connection,
                "SELECT concurrency_stamp::text FROM inventory.event_streams",
                Token
            )
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadableHistoryOrFailedSave_InARun_IsReportedAsFailedUntilTheCauseIsRemoved(
        bool sqlFault
    )
    {
        string connection = await SeedAsync();
        await Sql.ExecuteAsync(
            connection,
            sqlFault
                ? "UPDATE inventory.stock_position_current SET state = '[]'::jsonb; ALTER TABLE inventory.stock_position_current ADD CONSTRAINT regeneration_fault CHECK (state = '[]'::jsonb) NOT VALID"
                : "UPDATE inventory.events SET schema_version = 999 WHERE stream_version = 1",
            Token
        );
        string facts = await FactsAsync(connection);
        string stamp = await Sql.ScalarAsync<string>(
            connection,
            "SELECT concurrency_stamp::text FROM inventory.event_streams",
            Token
        );
        await using var provider = Maintenance(connection);
        using var output = new StringWriter();
        Assert.Equal(1, await RunAsync(provider, output));
        Assert.Equal("failed", Outcome(output));
        // Neither a history fault nor a fault in the rebuild's own save reports a saved head.
        Assert.Equal(JsonValueKind.Null, Report(output).GetProperty("version").ValueKind);
        Assert.DoesNotContain("writer-conflict", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(facts, await FactsAsync(connection));
        Assert.Equal(
            stamp,
            await Sql.ScalarAsync<string>(
                connection,
                "SELECT concurrency_stamp::text FROM inventory.event_streams",
                Token
            )
        );
        await Sql.ExecuteAsync(
            connection,
            sqlFault
                ? "ALTER TABLE inventory.stock_position_current DROP CONSTRAINT regeneration_fault"
                : "UPDATE inventory.events SET schema_version = 1 WHERE stream_version = 1",
            Token
        );
        Assert.Equal(0, await RunAsync(provider, new StringWriter()));
        Assert.Equal((3L, 5m), await ReadAsync(connection));
    }

    // The command's own budget: three fresh attempts, then exit 1 with `writer-conflict`.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentWrites_DuringARun_AreReplayedForAtMostThreeAttempts(bool exhaust)
    {
        string connection = await SeedAsync();
        int writes = 0;
        var barrier = new SaveBarrier
        {
            BeforeSave = async () =>
            {
                if (exhaust || writes == 0)
                {
                    await ReceiveAsync(connection);
                    writes++;
                }
            },
        };
        await using var provider = Maintenance(connection, barrier);
        using var output = new StringWriter();
        Assert.Equal(exhaust ? 1 : 0, await RunAsync(provider, output));
        Assert.Equal(exhaust ? "failed" : "completed", Outcome(output));
        Assert.Equal(exhaust ? 3 : 2, Report(output).GetProperty("attempts").GetInt32());
        if (exhaust)
            Assert.Equal("writer-conflict", Report(output).GetProperty("reason").GetString());

        Assert.Equal(exhaust ? 3 : 2, barrier.Contexts.Distinct().Count());
        Assert.Equal((3L + writes, 5m + writes), await ReadAsync(connection));
        foreach (var context in barrier.Contexts)
            Assert.Throws<ObjectDisposedException>(() => context.ChangeTracker.Entries().ToArray());

        if (exhaust)
        {
            await using var restarted = Maintenance(connection);
            Assert.Equal(0, await RunAsync(restarted, new StringWriter()));
            Assert.Equal((3L + writes, 5m + writes), await ReadAsync(connection));
        }
    }

    // The library's RegenerationBehaviour proves when each exception is thrown; this case proves
    // what the command makes of it. Cancellation that interrupts the commit is not `cancelled`: the
    // repair may be durable, and here it is.
    [Theory]
    [InlineData("commit-io", 4, "indeterminate", "IOException")]
    [InlineData("commit-cancelled", 4, "indeterminate", "cancellation")]
    [InlineData("save-cancelled", 130, "cancelled", "cancellation")]
    public async Task Interruption_OfARun_IsReportedAsCancelledOnlyBeforeTheCommit(
        string interruption,
        int exit,
        string outcome,
        string reason
    )
    {
        string connection = await SeedAsync();
        await Sql.ExecuteAsync(
            connection,
            "UPDATE inventory.stock_position_current SET state = '[]'::jsonb",
            Token
        );
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        IInterceptor interceptor =
            interruption == "save-cancelled"
                ? new CancelAfterSave(cancellation)
                : new LostCommitResponse(interruption == "commit-cancelled" ? cancellation : null);
        await using var provider = Maintenance(connection, interceptor);
        using var output = new StringWriter();
        Assert.Equal(exit, await RunAsync(provider, output, cancellation.Token));

        var report = Report(output);
        Assert.Equal(outcome, report.GetProperty("outcome").GetString());
        Assert.Equal(reason, report.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, report.GetProperty("attempts").ValueKind);
        Assert.Equal(JsonValueKind.Null, report.GetProperty("version").ValueKind);
        Assert.DoesNotContain("Injected", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(
            exit == 130,
            await Sql.ScalarAsync<string>(
                connection,
                "SELECT state::text FROM inventory.stock_position_current",
                Token
            ) == "[]"
        );

        await using var restarted = Maintenance(connection);
        Assert.Equal(0, await RunAsync(restarted, new StringWriter()));
        Assert.Equal((3L, 5m), await ReadAsync(connection));
    }

    [Theory(Timeout = 120_000)]
    [InlineData("interrupt")]
    [InlineData("kill")]
    public async Task Run_InterruptedOrKilled_ChangesNothingAndCompletesWhenRunAgain(
        string interruption
    )
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await SeedAsync();
        // The executable runs on the worker's restricted Inventory login.
        string runtime = TestLogins.New(connection, "regeneration_");
        await WorkerLogins.CreateInventoryAsync(connection, runtime, token);
        await Sql.ExecuteAsync(
            connection,
            "UPDATE inventory.stock_position_current SET state = '[]'::jsonb",
            token
        );
        string stamp = await Sql.ScalarAsync<string>(
            connection,
            "SELECT concurrency_stamp::text FROM inventory.event_streams",
            token
        );
        await using var blocker = new NpgsqlConnection(connection);
        await blocker.OpenAsync(token);
        await using var transaction = await blocker.BeginTransactionAsync(token);
        await using (
            var command = new NpgsqlCommand(
                "SELECT 1 FROM inventory.event_streams FOR UPDATE",
                blocker,
                transaction
            )
        )
            await command.ExecuteScalarAsync(token);

        var child = StartProcess(runtime);
        await using (child)
        {
            // The replayed repair's header UPDATE waits on the blocker's row lock.
            await child.WaitWhileRunningAsync(
                waiting => Wait.UntilBlockedAsync(connection, 1, waiting),
                token
            );
            if (interruption == "interrupt")
            {
                // The executable's real Ctrl+C/SIGINT path on the Linux CI host.
                await child.SignalAsync("-INT", token);
                Assert.True(await child.WaitForExitAsync(token) == 130, child.Output);
                Assert.Equal("cancelled", Outcome(child.StandardOutput));
            }
            else
            {
                await child.KillAsync(token);
                Assert.NotEqual(0, await child.WaitForExitAsync(token));
                Assert.Empty(child.StandardOutput);
            }
        }

        await transaction.RollbackAsync(token);
        Assert.Equal(
            stamp,
            await Sql.ScalarAsync<string>(
                connection,
                "SELECT concurrency_stamp::text FROM inventory.event_streams",
                token
            )
        );
        Assert.Equal(
            "[]",
            await Sql.ScalarAsync<string>(
                connection,
                "SELECT state::text FROM inventory.stock_position_current",
                token
            )
        );
        for (int repeat = 0; repeat < 2; repeat++)
        {
            await using var restarted = StartProcess(runtime);
            Assert.True(await restarted.WaitForExitAsync(token) == 0, restarted.Output);
            Assert.Equal("completed", Outcome(restarted.StandardOutput));
        }

        Assert.Equal((3L, 5m), await ReadAsync(connection));
    }

    [Fact(Timeout = 60_000)]
    public async Task RegenerationCommand_OnTheSetupLogin_ExitsAndLeavesTheStateRowUnrepaired()
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await SeedAsync();
        await Sql.ExecuteAsync(
            connection,
            "UPDATE inventory.stock_position_current SET state = '[]'::jsonb",
            token
        );
        string facts = await FactsAsync(connection);
        // The database owner, which is the container's superuser.
        await using var child = new ChildHost(
            typeof(StockRegeneration).Assembly,
            new() { ["ConnectionStrings__Inventory"] = connection },
            "--regenerate-stock",
            Owner,
            Id.ToString()
        );
        Assert.True(await child.WaitForExitAsync(token) == 64, child.Output);
        Assert.True(child.StandardOutput.Trim().Length == 0, child.StandardOutput);
        Assert.Equal(facts, await FactsAsync(connection));
        Assert.Equal(
            "[]",
            await Sql.ScalarAsync<string>(
                connection,
                "SELECT state::text FROM inventory.stock_position_current",
                token
            )
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedTenantInitialization_InARun_IsReportedAsFailedAndDisposesTheInitializer(
        bool cleanupFails
    )
    {
        string connection = await SeedAsync();
        string facts = await FactsAsync(connection);
        string stamp = await Sql.ScalarAsync<string>(
            connection,
            "SELECT concurrency_stamp::text FROM inventory.event_streams",
            Token
        );
        var created = new List<FailedTenantInitializer>();
        var services = StockRegeneration.CreateServices(connection);
        services.AddScoped<ITenantContextInitializer>(_ =>
        {
            var initializer = new FailedTenantInitializer(cleanupFails);
            created.Add(initializer);
            return initializer;
        });
        await using var provider = services.BuildServiceProvider();
        using var output = new StringWriter();
        Assert.Equal(1, await RunAsync(provider, output));
        Assert.Equal("failed", Outcome(output));
        // A thrown failure carries no attempt count.
        Assert.Equal(JsonValueKind.Null, Report(output).GetProperty("attempts").ValueKind);
        Assert.Equal(
            cleanupFails ? "AggregateException" : "InvalidOperationException",
            Report(output).GetProperty("reason").GetString()
        );
        var failed = Assert.Single(created);
        Assert.True(failed.Disposed);
        Assert.Equal(Owner, failed.Context!.RequireTenant().Value);
        var failure = await Assert.ThrowsAnyAsync<Exception>(() =>
            StockPositionMaintenance.RegenerateAsync(
                provider.GetRequiredService<IServiceScopeFactory>(),
                Owner,
                Id,
                new() { MaxAttempts = 3 },
                Token
            )
        );
        if (cleanupFails)
        {
            Assert.Collection(
                Assert.IsType<AggregateException>(failure).InnerExceptions,
                error => Assert.IsType<InvalidOperationException>(error),
                error => Assert.IsType<IOException>(error)
            );
        }
        else
            Assert.IsType<InvalidOperationException>(failure);

        Assert.Equal(2, created.Count);
        Assert.All(created, item => Assert.True(item.Disposed));
        Assert.Equal(facts, await FactsAsync(connection));
        Assert.Equal(
            stamp,
            await Sql.ScalarAsync<string>(
                connection,
                "SELECT concurrency_stamp::text FROM inventory.event_streams",
                Token
            )
        );
    }

    private static ServiceProvider Maintenance(string connection, IInterceptor? barrier = null)
    {
        var services = StockRegeneration.CreateServices(connection);
        if (barrier is not null)
            services.AddDbContext<InventoryDbContext>(options => options.AddInterceptors(barrier));

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private static ServiceProvider Consumer(string connection)
    {
        var services = StockRegeneration.CreateServices(connection);
        services.AddStockPositionCommands();
        services.AddStockPositionQueries();
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private async Task<string> SeedAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var provider = Consumer(connection);
        await using (var scope = Scope(provider))
        {
            var database = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            await database.Database.MigrateAsync(Token);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.IsType<StockPositionChangeResult.Changed>(
                await scope
                    .ServiceProvider.GetRequiredService<IStockPositionCommands>()
                    .OpenAsync(
                        new OpenStockPosition(Id, Guid.NewGuid(), Guid.NewGuid(), "EA"),
                        Token
                    )
            );
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await ReceiveAsync(connection, 1, [new StockReceipt(2), new StockReceipt(3)]);
        return connection;
    }

    private static async Task ReceiveAsync(
        string connection,
        long? expected = null,
        StockReceipt[]? receipts = null
    )
    {
        await using var provider = Consumer(connection);
        await using var scope = Scope(provider);
        var database = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        long version = expected
            ?? (
                await scope
                    .ServiceProvider.GetRequiredService<IStockPositionQueries>()
                    .ReadCurrentAsync(Id, Token)
            )!.Version;
        Assert.IsType<StockPositionChangeResult.Changed>(
            await scope
                .ServiceProvider.GetRequiredService<IStockPositionCommands>()
                .ReceiveAsync(
                    new ReceiveStock(Id, version, receipts ?? [new StockReceipt(1)]),
                    Token
                )
        );
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    private static async Task<(long, decimal)> ReadAsync(string connection)
    {
        await using var provider = Consumer(connection);
        await using var scope = Scope(provider);
        var current = (
            await scope
                .ServiceProvider.GetRequiredService<IStockPositionQueries>()
                .ReadCurrentAsync(Id, Token)
        )!;
        return (current.Version, current.OnHand);
    }

    private static AsyncServiceScope Scope(ServiceProvider provider)
    {
        var scope = provider.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId(Owner)));
        return scope;
    }

    private static Task<int> RunAsync(
        ServiceProvider provider,
        TextWriter output,
        CancellationToken? token = null
    ) =>
        StockRegeneration.RunAsync(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Owner,
            Id,
            output,
            token ?? Token
        );

    // The host prints exactly one terminal JSON line per invocation.
    private static JsonElement Report(StringWriter output) =>
        JsonSerializer.Deserialize<JsonElement>(
            Assert.Single(
                output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            )
        );

    private static string Outcome(StringWriter output) =>
        Report(output).GetProperty("outcome").GetString()!;

    private static string? Outcome(string output)
    {
        using var lines = new StringReader(output);
        string? line = lines.ReadLine();
        Assert.NotNull(line);
        Assert.Null(lines.ReadLine());
        return JsonSerializer.Deserialize<JsonElement>(line).GetProperty("outcome").GetString();
    }

    private static Task<string> FactsAsync(string connection) =>
        Sql.ScalarAsync<string>(
            connection,
            """
            SELECT jsonb_build_object(
                'headers', (SELECT jsonb_agg(to_jsonb(s) - 'concurrency_stamp') FROM inventory.event_streams s),
                'events', (SELECT jsonb_agg(to_jsonb(e) ORDER BY stream_version) FROM inventory.events e))::text
            """,
            Token
        );

    private static ChildHost StartProcess(string connection) =>
        new(
            typeof(StockRegeneration).Assembly,
            new() { ["ConnectionStrings__Inventory"] = connection },
            "--regenerate-stock",
            Owner,
            Id.ToString()
        );

    private sealed class FailedTenantInitializer(bool cleanupFails)
        : ITenantContextInitializer,
            IDisposable
    {
        internal TenantContext? Context { get; private set; }
        internal bool Disposed { get; private set; }

        public void Initialize(TenantContext context)
        {
            Context = context;
            throw new InvalidOperationException("Injected tenant establishment failure.");
        }

        public void Dispose()
        {
            Disposed = true;
            if (cleanupFails)
                throw new IOException("Injected initializer cleanup failure.");
        }
    }

    // The commit reached the server; only its acknowledgment is lost, or interrupted when a source
    // is given.
    private sealed class LostCommitResponse(CancellationTokenSource? cancellation)
        : DbTransactionInterceptor
    {
        public override async Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (cancellation is null)
                throw new IOException("Injected acknowledgment loss.");

            await cancellation.CancelAsync();
            throw new OperationCanceledException("Injected cancellation.", cancellation.Token);
        }
    }

    private sealed class CancelAfterSave(CancellationTokenSource cancellation)
        : SaveChangesInterceptor
    {
        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            await cancellation.CancelAsync();
            return result;
        }
    }

    private sealed class SaveBarrier : SaveChangesInterceptor
    {
        internal required Func<Task> BeforeSave { get; init; }
        internal List<DbContext> Contexts { get; } = [];

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Contexts.Add(eventData.Context!);
            await BeforeSave();
            return result;
        }
    }
}
