using System.Collections.Concurrent;
using System.Diagnostics;
using Gloaming.EventSourcing.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.Postgres.IntegrationTests.FeedConsumer;

namespace Gloaming.EventSourcing.Postgres.IntegrationTests;

public sealed class FeedOutputTests(PostgreSqlFixture postgres) : IClassFixture<PostgreSqlFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeepNativeJsonOutputRetainsSemanticStoredComparison(bool mutate)
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        string json = new string('[', 65) + "1" + new string(']', 65);
        var generation = new ProjectionGeneration<Outputs>("json", "v1", "json-v1", (db, _, _, _) =>
        {
            db.Add(new JsonRow { Json = json });
            return Task.CompletedTask;
        });
        await using (
            var services = Services(connection, new AlterOutput(mutate ? "json" : "control"))
        )
            Assert.Equal(
                mutate ? ProjectionStatus.Failed : ProjectionStatus.Applied,
                (await Feed(services).ProjectNextAsync(generation, Limits, Token)).Status
            );

        await using var fresh = Services(connection);
        Assert.Equal(
            mutate ? ProjectionStatus.Applied : ProjectionStatus.NoWork,
            (await Feed(fresh).ProjectNextAsync(generation, Limits, Token)).Status
        );
        await using var scope = fresh.CreateAsyncScope();
        Assert.Equal(
            json,
            (
                await scope
                    .ServiceProvider.GetRequiredService<Outputs>()
                    .Set<JsonRow>()
                    .SingleAsync(Token)
            ).Json
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InsertDefaultsDoNotPermitChangingExplicitInsertedOrUpdatedValues(bool update)
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        if (update)
        {
            await using var initial = Services(connection);
            Assert.Equal(
                ProjectionStatus.Applied,
                (await Feed(initial).ProjectNextAsync(Amount(10), Limits, Token)).Status
            );
            await LedgerAsync(connection, 2, 5, Token);
        }

        await using (var altered = Services(connection, new AlterOutput("default")))
            Assert.Equal(
                ProjectionStatus.Failed,
                (await Feed(altered).ProjectNextAsync(Amount(15), Limits, Token)).Status
            );

        await using var normal = Services(connection);
        Assert.Equal(
            ProjectionStatus.Applied,
            (await Feed(normal).ProjectNextAsync(Amount(15), Limits, Token)).Status
        );
        await using var scope = normal.CreateAsyncScope();
        var row = await scope
            .ServiceProvider.GetRequiredService<Outputs>()
            .Set<AmountRow>()
            .SingleAsync(Token);
        Assert.Equal(15, row.Amount);
        Assert.Equal(30, row.Computed);
        Assert.True(row.Id > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeByteaHasAnIndependentSnapshotAndStructuralStoredComparison(bool mutate)
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        var generation = new ProjectionGeneration<Outputs>(
            "bytes",
            "v1",
            "bytes-v1",
            (db, selected, _, _) =>
            {
                db.Add(new BinaryRow { Generation = selected, Bytes = [1, 2] });
                return Task.CompletedTask;
            }
        );
        await using (
            var services = Services(connection, new AlterOutput(mutate ? "bytes" : "control"))
        )
            Assert.Equal(
                mutate ? ProjectionStatus.Failed : ProjectionStatus.Applied,
                (await Feed(services).ProjectNextAsync(generation, Limits, Token)).Status
            );

        await using var fresh = Services(connection);
        Assert.Equal(
            mutate ? ProjectionStatus.Applied : ProjectionStatus.NoWork,
            (await Feed(fresh).ProjectNextAsync(generation, Limits, Token)).Status
        );
        await using var scope = fresh.CreateAsyncScope();
        Assert.Equal(
            [1, 2],
            (
                await scope
                    .ServiceProvider.GetRequiredService<Outputs>()
                    .Set<BinaryRow>()
                    .SingleAsync(Token)
            ).Bytes
        );
    }

    // PostgreSQL keeps microseconds (Npgsql truncates the ticks it sends) and the column's numeric
    // scale; .NET keeps 100 ns ticks and the staged decimal. The stored row is evidence of the
    // staged value as its column stores it.
    // Scaled is mapped without the deployed column's scale, so its stored value compares by value.
    [Theory]
    [InlineData("timestamp", false)]
    [InlineData("numeric", false)]
    [InlineData("timestamp", true)]
    [InlineData("numeric", true)]
    [InlineData("scale", true)]
    public async Task ColumnRoundedValuesAreStoredEvidenceButChangedValuesAreNot(
        string rounded,
        bool alter
    )
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var generation = new ProjectionGeneration<Outputs>(
            "rounded",
            "v1",
            "rounded-v1",
            (db, selected, _, _) =>
            {
                db.Add(
                    new RoundedRow
                    {
                        Generation = selected,
                        At = rounded == "timestamp" ? at.AddTicks(1) : at,
                        Amount = rounded == "numeric" ? 1.005m : 1.01m,
                        Scaled = 1.5m,
                    }
                );
                return Task.CompletedTask;
            }
        );
        await using (
            var services = Services(connection, new AlterOutput(alter ? rounded : "control"))
        )
        {
            var result = await Feed(services).ProjectNextAsync(generation, Limits, Token);
            if (alter)
                Assert.Equal(
                    "Selected projection values differ from the native stored row.",
                    Assert.IsType<InvalidOperationException>(result.Error).Message
                );
            else
                Assert.Null(result.Error);

            Assert.Equal(alter ? ProjectionStatus.Failed : ProjectionStatus.Applied, result.Status);
        }

        await using var fresh = Services(connection);
        Assert.Equal(
            alter ? ProjectionStatus.Applied : ProjectionStatus.NoWork,
            (await Feed(fresh).ProjectNextAsync(generation, Limits, Token)).Status
        );
        await using var scope = fresh.CreateAsyncScope();
        var row = await scope
            .ServiceProvider.GetRequiredService<Outputs>()
            .Set<RoundedRow>()
            .SingleAsync(Token);
        Assert.Equal(at, row.At);
        Assert.Equal(1.01m, row.Amount);
        Assert.Equal(1.5m, row.Scaled);
    }

    // A column collation may call two different strings equal; the evidence stays exact.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TextEvidenceIsExactUnderANondeterministicColumnCollation(bool alter)
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        var generation = new ProjectionGeneration<Outputs>(
            "labels",
            "v1",
            "labels-v1",
            (db, _, _, _) =>
            {
                db.Add(new LabelRow { Label = "Value" });
                return Task.CompletedTask;
            }
        );
        await using var services = Services(
            connection,
            new AlterOutput(alter ? "case" : "control")
        );
        var result = await Feed(services).ProjectNextAsync(generation, Limits, Token);
        if (alter)
            Assert.Equal(
                "Selected projection values differ from the native stored row.",
                Assert.IsType<InvalidOperationException>(result.Error).Message
            );
        else
            Assert.Null(result.Error);

        Assert.Equal(alter ? ProjectionStatus.Failed : ProjectionStatus.Applied, result.Status);
    }

    // A selected key that the deployed table does not keep unique cannot identify its stored row.
    [Fact]
    public async Task AKeyMatchingSeveralStoredRowsIsNotEvidence()
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        await SqlAsync(connection, "INSERT INTO app.unkeyed_rows VALUES(1, 5)", Token);
        var generation = new ProjectionGeneration<Outputs>(
            "unkeyed",
            "v1",
            "unkeyed-v1",
            (db, _, _, _) =>
            {
                db.Add(new UnkeyedRow { Id = 1, Value = 5 });
                return Task.CompletedTask;
            }
        );
        await using var services = Services(connection);
        var result = await Feed(services).ProjectNextAsync(generation, Limits, Token);
        Assert.Equal(ProjectionStatus.Failed, result.Status);
        Assert.Equal(
            "Selected projection values differ from the native stored row.",
            Assert.IsType<InvalidOperationException>(result.Error).Message
        );
    }

    // Rows of several output tables are verified together, not with one read per row.
    [Theory]
    [InlineData(3, 1)]
    [InlineData(ProjectionWritesParameterBudget / 4 + 1, 2)]
    public async Task OutputVerificationReadsThePageInOneStatementPerParameterBudget(
        int amounts,
        int statements
    )
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        var generation = new ProjectionGeneration<Outputs>(
            "batched",
            "v1",
            "batched-v1",
            (db, selected, _, _) =>
            {
                for (int i = 0; i < amounts; i++)
                    db.Add(new AmountRow { Generation = selected, Amount = i });

                db.Add(new BinaryRow { Generation = selected, Bytes = [1] });
                db.Add(new BinaryRow { Generation = selected, Bytes = [2] });
                return Task.CompletedTask;
            }
        );
        await using var services = Services(connection);
        string[] reads = await NpgsqlStatementsAsync(async () =>
            Assert.Equal(
                ProjectionStatus.Applied,
                (await Feed(services).ProjectNextAsync(generation, Limits, Token)).Status
            )
        );
        string[] verification = reads
            .Where(sql =>
                sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && (
                    sql.Contains("amounts", StringComparison.Ordinal)
                    || sql.Contains("binary_rows", StringComparison.Ordinal)
                )
            )
            .ToArray();
        Assert.True(
            verification.Length == statements,
            $"{verification.Length} verification reads:{Environment.NewLine}"
                + string.Join(Environment.NewLine, verification.Take(5))
        );
    }

    // Mirrors the internal verification budget; Npgsql binds at most 65,535 parameters per statement.
    private const int ProjectionWritesParameterBudget = 32_767;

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

    [Fact]
    public async Task DeletionEvidenceUsesTheSelectedKeyAfterSavePreparation()
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        await using var normal = Services(connection);
        Assert.Equal(
            ProjectionStatus.Applied,
            (await Feed(normal).ProjectNextAsync(Amount(10), Limits, Token)).Status
        );
        await LedgerAsync(connection, 2, 5, Token);
        var deletion = new ProjectionGeneration<Outputs>(
            "amount",
            "v1",
            "amount-v1",
            async (db, _, _, ct) => db.Remove(await db.Set<AmountRow>().SingleAsync(ct))
        );
        await using (var altered = Services(connection, new AlterOutput("delete")))
            Assert.Equal(
                ProjectionStatus.Failed,
                (await Feed(altered).ProjectNextAsync(deletion, Limits, Token)).Status
            );

        Assert.Equal(
            ProjectionStatus.Applied,
            (await Feed(normal).ProjectNextAsync(deletion, Limits, Token)).Status
        );
        await using var scope = normal.CreateAsyncScope();
        Assert.Empty(
            await scope
                .ServiceProvider.GetRequiredService<Outputs>()
                .Set<AmountRow>()
                .ToArrayAsync(Token)
        );
    }

    private async Task<string> SetupAsync()
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await SchemaAsync(connection, Token);
        await InstallAsync(connection, Token);
        await SqlAsync(
            connection,
            """
            CREATE TABLE app.amounts(id integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                generation text NOT NULL, amount integer NOT NULL DEFAULT 0,
                computed integer GENERATED ALWAYS AS (amount * 2) STORED);
            CREATE TABLE app.binary_rows(id integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                generation text NOT NULL, bytes bytea NOT NULL);
            CREATE TABLE app.json_rows(id integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                json jsonb NOT NULL);
            CREATE TABLE app.rounded_rows(id integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                generation text NOT NULL, at timestamptz NOT NULL, amount numeric(10,2) NOT NULL,
                scaled numeric(12,4) NOT NULL);
            CREATE COLLATION app.case_insensitive (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
            CREATE TABLE app.labels(id integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                label text COLLATE app.case_insensitive NOT NULL);
            CREATE TABLE app.unkeyed_rows(id integer NOT NULL, value integer NOT NULL);
            """,
            Token
        );
        return connection;
    }

    [Theory]
    [InlineData("array")]
    [InlineData("complex")]
    [InlineData("view")]
    public async Task UnsupportedOutputShapeCannotCommitProgress(string shape)
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        await using var services = Services(connection);
        var generation = new ProjectionGeneration<Outputs>(
            "unsupported",
            "v1",
            "scalar-only",
            (db, _, _, _) =>
            {
                if (shape == "complex")
                    db.Add(new ComplexRow { Point = new() { Value = 10 } });
                else if (shape == "view")
                    db.Add(new DualReadRow { Value = 10 });
                else
                    db.Add(new ArrayRow { Values = [10] });

                return Task.CompletedTask;
            }
        );
        var result = await Feed(services).ProjectNextAsync(generation, Limits, Token);
        Assert.Equal(ProjectionStatus.Failed, result.Status);
        Assert.IsType<InvalidOperationException>(result.Error);
        var scalar = new ProjectionGeneration<Outputs>(
            "unsupported",
            "v1",
            "scalar-only",
            (db, _, _, _) =>
            {
                db.Add(new AmountRow { Generation = "v1", Amount = 10 });
                return Task.CompletedTask;
            }
        );
        Assert.Equal(
            ProjectionStatus.Applied,
            (await Feed(services).ProjectNextAsync(scalar, Limits, Token)).Status
        );
    }

    private static ProjectionGeneration<Outputs> Amount(int amount) =>
        new("amount", "v1", "amount-v1", async (db, selected, _, ct) =>
        {
            var row = await db.Set<AmountRow>().SingleOrDefaultAsync(ct);
            if (row is null)
            {
                row = new() { Generation = selected };
                db.Add(row);
            }

            row.Amount = amount;
        });

    private static ServiceProvider Services(
        string connection,
        params IInterceptor[] interceptors
    ) =>
        new ServiceCollection()
            .AddDbContext<Outputs>(options =>
                options.UseNpgsql(connection).AddInterceptors(interceptors)
            )
            .BuildServiceProvider();

    private static PostgresEventFeed<Outputs> Feed(ServiceProvider services) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), Location);

    private sealed class Outputs(DbContextOptions<Outputs> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var amount = modelBuilder.Entity<AmountRow>();
            amount.ToTable("amounts", "app");
            amount.HasKey(x => x.Id);
            amount.Property(x => x.Id).HasColumnName("id");
            amount.Property(x => x.Generation).HasColumnName("generation");
            amount.Property(x => x.Amount).HasColumnName("amount").HasDefaultValue(0);
            amount
                .Property(x => x.Computed)
                .HasColumnName("computed")
                .HasComputedColumnSql("amount * 2", stored: true);
            var binary = modelBuilder.Entity<BinaryRow>();
            binary.ToTable("binary_rows", "app");
            binary.HasKey(x => x.Id);
            binary.Property(x => x.Id).HasColumnName("id");
            binary.Property(x => x.Generation).HasColumnName("generation");
            binary.Property(x => x.Bytes).HasColumnName("bytes");
            var json = modelBuilder.Entity<JsonRow>();
            json.ToTable("json_rows", "app");
            json.Property(x => x.Id).HasColumnName("id");
            json.Property(x => x.Json).HasColumnName("json").HasColumnType("jsonb");
            var rounded = modelBuilder.Entity<RoundedRow>();
            rounded.ToTable("rounded_rows", "app");
            rounded.Property(x => x.Id).HasColumnName("id");
            rounded.Property(x => x.Generation).HasColumnName("generation");
            rounded.Property(x => x.At).HasColumnName("at");
            rounded.Property(x => x.Amount).HasColumnName("amount").HasPrecision(10, 2);
            rounded.Property(x => x.Scaled).HasColumnName("scaled");
            var labels = modelBuilder.Entity<LabelRow>();
            labels.ToTable("labels", "app");
            labels.Property(x => x.Id).HasColumnName("id");
            labels.Property(x => x.Label).HasColumnName("label");
            var unkeyed = modelBuilder.Entity<UnkeyedRow>();
            unkeyed.ToTable("unkeyed_rows", "app");
            unkeyed.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            unkeyed.Property(x => x.Value).HasColumnName("value");
            modelBuilder.Entity<ArrayRow>().ToTable("unsupported_arrays", "app");
            var complex = modelBuilder.Entity<ComplexRow>();
            complex.ToTable("unsupported_complex", "app");
            complex.ComplexProperty(x => x.Point).IsRequired();
            var dual = modelBuilder.Entity<DualReadRow>();
            dual.ToTable("unsupported_dual", "app");
            dual.ToView("different_read_source", "app");
        }
    }

    private sealed class AmountRow
    {
        public int Id { get; set; }
        public string Generation { get; set; } = null!;
        public int Amount { get; set; }
        public int Computed { get; set; }
    }

    private sealed class BinaryRow
    {
        public int Id { get; set; }
        public string Generation { get; set; } = null!;
        public byte[] Bytes { get; set; } = null!;
    }

    private sealed class JsonRow
    {
        public int Id { get; set; }
        public string Json { get; set; } = null!;
    }

    private sealed class RoundedRow
    {
        public int Id { get; set; }
        public string Generation { get; set; } = null!;
        public DateTimeOffset At { get; set; }
        public decimal Amount { get; set; }
        public decimal Scaled { get; set; }
    }

    private sealed class UnkeyedRow
    {
        public int Id { get; set; }
        public int Value { get; set; }
    }

    private sealed class LabelRow
    {
        public int Id { get; set; }
        public string Label { get; set; } = null!;
    }

    private sealed class AlterOutput(string mode) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            var database = eventData.Context!;
            if (mode == "default")
                foreach (var entry in database.ChangeTracker.Entries<AmountRow>())
                    entry.Entity.Amount = 0;
            else if (mode == "bytes")
                foreach (var entry in database.ChangeTracker.Entries<BinaryRow>())
                    entry.Entity.Bytes[0] = 99;
            else if (mode == "delete")
            {
                var row = database.ChangeTracker.Entries<AmountRow>().Single();
                database.ChangeTracker.AcceptAllChanges();
                row.Entity.Id = int.MaxValue;
                return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));
            }
            else if (mode == "json")
                foreach (var entry in database.ChangeTracker.Entries<JsonRow>())
                    entry.Entity.Json = "[2]";
            else if (mode == "timestamp")
                foreach (var entry in database.ChangeTracker.Entries<RoundedRow>())
                    entry.Entity.At = entry.Entity.At.AddSeconds(1);
            else if (mode == "numeric")
                foreach (var entry in database.ChangeTracker.Entries<RoundedRow>())
                    entry.Entity.Amount += 1;
            else if (mode == "scale")
                foreach (var entry in database.ChangeTracker.Entries<RoundedRow>())
                    entry.Entity.Scaled += 1;
            else if (mode == "case")
                foreach (var entry in database.ChangeTracker.Entries<LabelRow>())
                    entry.Entity.Label = entry.Entity.Label.ToUpperInvariant();

            return ValueTask.FromResult(result);
        }
    }

    private sealed class ArrayRow
    {
        public int Id { get; set; }
        public int[] Values { get; set; } = null!;
    }

    private sealed class ComplexRow
    {
        public int Id { get; set; }
        public Point Point { get; set; } = null!;
    }

    private sealed class Point
    {
        public int Value { get; set; }
    }

    private sealed class DualReadRow
    {
        public int Id { get; set; }
        public int Value { get; set; }
    }
}
