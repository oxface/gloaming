using System.Collections.Concurrent;
using System.Diagnostics;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

public sealed class FeedOutputTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);
    private readonly PostgresFeedHarness _harness = new(postgres);

    // The turn trusts the context's save and the callback's own SQL. It reads no output back, so
    // any EF mapping and any write path inside the turn's transaction commits with the checkpoint.
    [Theory]
    [InlineData("staged", "amounts")]
    [InlineData("save", "amounts")]
    [InlineData("sql", "amounts")]
    [InlineData("array", "array_rows")]
    [InlineData("complex", "complex_rows")]
    public async Task ReducerOutput_StagedSavedOrSql_CommitsWithTheCheckpointWithoutBeingReadBack(
        string path,
        string table
    )
    {
        string connection = await SetupAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        var generation = new ProjectionGeneration("outputs", "v1", "outputs-v1");
        var projection = new Inline(
            async (db, selected, _, ct) =>
            {
                if (path == "array")
                    db.Add(new ArrayRow { Generation = selected, Amounts = [10] });
                else if (path == "complex")
                    db.Add(
                        new ComplexRow
                        {
                            Generation = selected,
                            Point = new() { Value = 10 },
                        }
                    );
                else if (path == "sql")
                    await db.Database.ExecuteSqlAsync(
                        $"INSERT INTO app.amounts(generation, amount) VALUES({selected}, 10)",
                        ct
                    );
                else
                {
                    db.Add(new AmountRow { Generation = selected, Amount = 10 });
                    if (path == "save")
                        await db.SaveChangesAsync(ct);
                }
            }
        );
        await using var services = Services(connection);
        var runner = new ProjectionRunner<Outputs>(
            services.GetRequiredService<IServiceScopeFactory>(),
            _harness.Feed
        );

        ProjectionTurnResult? result = null;
        string[] statements = await NpgsqlStatementsAsync(async () =>
            result = await runner.ProjectNextAsync(generation, projection, Limits, Token)
        );

        Assert.Equal(ProjectionTurnStatus.Applied, result!.Status);
        string[] reads = statements
            .Where(statement =>
                statement.Contains(table, StringComparison.Ordinal)
                && !statement.TrimStart().StartsWith("INSERT", StringComparison.Ordinal)
            )
            .ToArray();
        Assert.True(reads.Length == 0, string.Join(Environment.NewLine, reads));
        Assert.Equal(
            ProjectionTurnStatus.NoWork,
            (await runner.ProjectNextAsync(generation, projection, Limits, Token)).Status
        );
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        await using var count = new NpgsqlCommand($"SELECT count(*) FROM app.{table}", session);
        Assert.Equal(1L, await count.ExecuteScalarAsync(Token));
    }

    // The turn runs no change detection of its own, as native EF saving doesn't with automatic
    // detection off: an edit the callback leaves undetected is not written, yet the checkpoint
    // advances. A callback that turns detection off calls DetectChanges itself.
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 10)]
    public async Task ReducerEdit_WithAutomaticDetectionOff_IsSavedOnlyIfDetected(
        bool detect,
        int stored
    )
    {
        string connection = await SetupAsync();
        await _harness.SqlAsync(
            connection,
            "INSERT INTO app.amounts(generation, amount) VALUES ('v1', 1);"
        );
        await _harness.LedgerAsync(connection, 1, 10);
        var generation = new ProjectionGeneration("outputs", "v1", "outputs-v1");
        var projection = new Inline(
            async (db, _, _, ct) =>
            {
                db.ChangeTracker.AutoDetectChangesEnabled = false;
                var row = await db.Set<AmountRow>().SingleAsync(ct);
                row.Amount = 10;
                if (detect)
                    db.ChangeTracker.DetectChanges();
            }
        );
        await using var services = Services(connection);
        var runner = new ProjectionRunner<Outputs>(
            services.GetRequiredService<IServiceScopeFactory>(),
            _harness.Feed
        );

        Assert.Equal(
            ProjectionTurnStatus.Applied,
            (await runner.ProjectNextAsync(generation, projection, Limits, Token)).Status
        );
        Assert.Equal(
            ProjectionTurnStatus.NoWork,
            (await runner.ProjectNextAsync(generation, projection, Limits, Token)).Status
        );
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        await using var amount = new NpgsqlCommand("SELECT amount FROM app.amounts", session);
        Assert.Equal(stored, await amount.ExecuteScalarAsync(Token));
    }

    private static async Task<string[]> NpgsqlStatementsAsync(Func<Task> action)
    {
        var statements = new ConcurrentQueue<string>();
        using var source = new ActivitySource("Gloaming.Tests.FeedOutput");
        ActivityTraceId trace = default;
        using var listener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate.Name == "Npgsql" || candidate == source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.Source.Name == "Npgsql" && activity.TraceId == trace)
                    statements.Enqueue(
                        activity.GetTagItem("db.query.text") as string
                            ?? activity.GetTagItem("db.statement") as string
                            ?? activity.DisplayName
                    );
            },
        };
        ActivitySource.AddActivityListener(listener);
        using (var probe = source.StartActivity("probe"))
        {
            trace = probe!.TraceId;
            await action();
        }

        return [.. statements];
    }

    private async Task<string> SetupAsync()
    {
        string connection = await _harness.CreateAsync();
        await _harness.SqlAsync(
            connection,
            """
            CREATE TABLE app.amounts(id integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                generation text NOT NULL, amount integer NOT NULL);
            CREATE TABLE app.array_rows(id integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                generation text NOT NULL, amounts integer[] NOT NULL);
            CREATE TABLE app.complex_rows(id integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                generation text NOT NULL, point_value integer NOT NULL);
            """
        );
        return connection;
    }

    private static ServiceProvider Services(string connection) =>
        new ServiceCollection()
            .AddDbContext<Outputs>(options => options.UseNpgsql(connection))
            .BuildServiceProvider();

    private sealed class Inline(Func<Outputs, string, FeedPage, CancellationToken, Task> apply)
        : IProjection<Outputs>
    {
        public Task ApplyAsync(
            Outputs database,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        ) => apply(database, generation, page, cancellationToken);
    }

    private sealed class Outputs(DbContextOptions<Outputs> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var amount = modelBuilder.Entity<AmountRow>();
            amount.ToTable("amounts", "app");
            amount.Property(x => x.Id).HasColumnName("id");
            amount.Property(x => x.Generation).HasColumnName("generation");
            amount.Property(x => x.Amount).HasColumnName("amount");
            var array = modelBuilder.Entity<ArrayRow>();
            array.ToTable("array_rows", "app");
            array.Property(x => x.Id).HasColumnName("id");
            array.Property(x => x.Generation).HasColumnName("generation");
            array.Property(x => x.Amounts).HasColumnName("amounts");
            var complex = modelBuilder.Entity<ComplexRow>();
            complex.ToTable("complex_rows", "app");
            complex.Property(x => x.Id).HasColumnName("id");
            complex.Property(x => x.Generation).HasColumnName("generation");
            complex.ComplexProperty(
                x => x.Point,
                point => point.Property(x => x.Value).HasColumnName("point_value")
            );
        }
    }

    private sealed class AmountRow
    {
        public int Id { get; set; }
        public string Generation { get; set; } = null!;
        public int Amount { get; set; }
    }

    private sealed class ArrayRow
    {
        public int Id { get; set; }
        public string Generation { get; set; } = null!;
        public int[] Amounts { get; set; } = null!;
    }

    private sealed class ComplexRow
    {
        public int Id { get; set; }
        public string Generation { get; set; } = null!;
        public Point Point { get; set; } = null!;
    }

    private sealed class Point
    {
        public int Value { get; set; }
    }
}
