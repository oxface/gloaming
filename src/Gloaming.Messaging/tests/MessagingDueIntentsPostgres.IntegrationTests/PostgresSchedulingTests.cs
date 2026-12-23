using System.Data;
using System.Data.Common;
using System.Text.Json;
using System.Transactions;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using IsolationLevel = System.Data.IsolationLevel;

namespace Gloaming.Messaging.DueIntentsPostgres.IntegrationTests;

// What only PostgreSQL has to prove about due intents and contribution sets: the release plan, row
// security, the isolation the row locks need, registration and the table names.
public sealed class PostgresSchedulingTests(PostgreSqlFixture postgres)
{
    private const string Scope = "global";
    private static readonly DateTimeOffset Due = new(2030, 3, 15, 9, 0, 0, TimeSpan.Zero);

    private static readonly PostgresDueIntents<Billing> Intents = new(
        PostgresScheduling.DueIntents,
        PostgresBilling.Outbox
    );

    private static readonly PostgresContributionSets<Billing> Sets = new(
        PostgresScheduling.Sets,
        PostgresScheduling.Contributions,
        new PostgresOutbox<Billing>(PostgresBilling.Outbox),
        Intents
    );

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Billing;

    // The scope's backlog stays in the pending index: release walks it in order from the scope's
    // earliest occurrence and stops at the maximum, so it neither sorts nor locks the rest.
    [Fact]
    public async Task DueIntentRelease_OverADeepBacklog_ReadsOnlyItsBatchFromThePendingIndex()
    {
        await using var database = await CreateAsync();
        await ExecuteAsync(
            database,
            $$"""
            INSERT INTO billing.due_intents
              (scope_key, schedule_id, occurrence_id, due_at, state, closed_at, message_id,
               route_key, message_name, schema_version, payload)
            SELECT CASE WHEN n % 2 = 0 THEN 'global' ELSE 'other' END, gen_random_uuid(),
                   gen_random_uuid(), timestamptz '2030-01-01 00:00Z' + n * interval '1 second',
                   CASE WHEN n % 5 = 0 THEN 3 ELSE 1 END, CASE WHEN n % 5 = 0 THEN now() END,
                   gen_random_uuid(), 'route', 'name', 1, '{}'
            FROM generate_series(1, 5000) AS n;
            ANALYZE billing.due_intents;
            """
        );
        using var statements = new PostgresStatements(database.ConnectionString);
        await using (var session = await OpenAsync(database.ConnectionString))
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            Assert.Equal(
                10,
                (await Intents.ReleaseAsync(transaction, Scope, Due, 10, Token)).Count
            );
            await transaction.RollbackAsync(Token);
        }

        var plan = await PostgresStatements.PlanAsync(
            database.ConnectionString,
            statements.Sent("SKIP LOCKED"),
            new Dictionary<string, object>
            {
                ["scope"] = Scope,
                ["cutoff"] = Due,
                ["maximum"] = 10,
            },
            Token
        );

        int locking = Array.FindIndex(plan, node => node.Type == "LockRows");
        var pending = plan[locking + 1];
        Assert.Equal("Index Scan", pending.Type);
        Assert.EndsWith(
            "(scope_key, due_at, schedule_id, occurrence_id) WHERE (state = 1)",
            pending.IndexDefinition,
            StringComparison.Ordinal
        );
        Assert.Contains("scope_key", pending.IndexCondition, StringComparison.Ordinal);
        Assert.Contains("due_at", pending.IndexCondition, StringComparison.Ordinal);
        Assert.Equal(0, pending.RowsRemovedByFilter);
    }

    // Retention selects from the scope's released and cancelled occurrences in closing order and stops
    // at the batch, so selecting a batch reads neither the pending backlog nor newer history.
    [Theory]
    [InlineData(5000, 50)]
    [InlineData(50, 5000)]
    public async Task DueIntentRetention_BesidePendingOccurrences_ReadsOnlyItsBatchFromTheClosedIndex(
        int pending,
        int closed
    )
    {
        await using var database = await CreateAsync();
        await ExecuteAsync(
            database,
            $$"""
            INSERT INTO billing.due_intents
              (scope_key, schedule_id, occurrence_id, due_at, state, closed_at, message_id,
               route_key, message_name, schema_version, payload)
            SELECT CASE WHEN n % 2 = 0 THEN 'global' ELSE 'other' END, gen_random_uuid(),
                   gen_random_uuid(), timestamptz '2019-01-01 00:00Z',
                   CASE WHEN n <= {{pending}} THEN 1 WHEN n % 3 = 0 THEN 2 ELSE 3 END,
                   CASE WHEN n > {{pending}}
                        THEN timestamptz '2020-01-01 00:00Z' + n * interval '1 second' END,
                   gen_random_uuid(), 'route', 'name', 1, '{}'
            FROM generate_series(1, {{pending + closed}}) AS n;
            ANALYZE billing.due_intents;
            """
        );
        var cutoff = new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var statements = new PostgresStatements(database.ConnectionString);
        await using (var session = await OpenAsync(database.ConnectionString))
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            Assert.Equal(10, await DeleteClosedAsync(transaction, cutoff, 10));
            await transaction.RollbackAsync(Token);
        }

        var plan = await PostgresStatements.PlanAsync(
            database.ConnectionString,
            statements.Sent("DELETE FROM"),
            new Dictionary<string, object>
            {
                ["scope"] = Scope,
                ["cutoff"] = cutoff,
                ["batch"] = 10,
            },
            Token
        );

        int limit = Array.FindIndex(plan, node => node.Type == "Limit");
        var selected = plan[limit + 1];
        Assert.EndsWith(
            "(scope_key, closed_at, schedule_id, occurrence_id) WHERE (closed_at IS NOT NULL)",
            selected.IndexDefinition,
            StringComparison.Ordinal
        );
        Assert.Contains("scope_key", selected.IndexCondition, StringComparison.Ordinal);
        Assert.Contains("closed_at", selected.IndexCondition, StringComparison.Ordinal);
        Assert.Equal(0, selected.RowsRemovedByFilter);
    }

    [Fact]
    public async Task DueIntentRelease_UnderRowSecurity_FillsItsBatchPastHiddenOccurrences()
    {
        await using var database = await CreateAsync();
        var hidden = Message("hidden");
        var visible = Message("admitted");
        await using (var transaction = await database.BeginTransactionAsync(Token))
        {
            await Intents.StageAsync(transaction, Key(), Due, hidden, Token);
            await Intents.StageAsync(transaction, Key(), Due.AddMinutes(1), visible, Token);
            await transaction.CommitAsync(Token);
        }

        await using (
            var session = await OpenAsNewRoleAsync(
                database,
                """
                ALTER TABLE billing.due_intents ENABLE ROW LEVEL SECURITY;
                CREATE POLICY admitted_occurrences ON billing.due_intents
                    USING (tenant_key IS DISTINCT FROM 'hidden');
                """
            )
        )
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            Assert.Equal(
                [visible.MessageId],
                await Intents.ReleaseAsync(transaction, Scope, Due.AddHours(1), 1, Token)
            );
            await transaction.CommitAsync(Token);
        }

        await using var remaining = await database.BeginTransactionAsync(Token);
        Assert.Equal(
            [hidden.MessageId],
            await Intents.ReleaseAsync(remaining, Scope, Due.AddHours(1), 100, Token)
        );
    }

    // Locking a row needs the right to update it, so PostgreSQL hides the set from the locking read
    // and the operation ends before its first write.
    [Fact]
    public async Task ContributionSet_ThatRowSecurityLetsTheRoleReadButNotUpdate_IsRejectedBeforeAnyWrite()
    {
        await using var database = await CreateAsync();
        var set = new ContributionSetKey(Scope, Guid.NewGuid(), Guid.NewGuid());
        await using (var transaction = await database.BeginTransactionAsync(Token))
        {
            await Sets.RegisterAsync(transaction, set, Definition(), Token);
            await transaction.CommitAsync(Token);
        }

        await using var session = await OpenAsNewRoleAsync(
            database,
            """
            ALTER TABLE billing.contribution_sets ENABLE ROW LEVEL SECURITY;
            CREATE POLICY readable_sets ON billing.contribution_sets FOR SELECT USING (true);
            """
        );
        Assert.Equal(1L, await CountAsync(session, "contribution_sets"));
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            await RefusedAsync(Sets.AddAsync(transaction, set, "ana", Value(), Token));
            await RefusedAsync(Sets.TimeoutAsync(transaction, set, Due, Token));
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(0L, await CountAsync(database, "contributions"));
        Assert.Equal(0L, await CountAsync(database, "outbox"));
    }

    // A set's other contributions are only counted, so adding one costs the same however large the
    // stored ones are.
    [Fact]
    public async Task Contribution_AddedBesideOthers_SelectsNoPayloadButItsOwnContributors()
    {
        await using var database = await CreateAsync();
        var set = new ContributionSetKey(Scope, Guid.NewGuid(), Guid.NewGuid());
        await using var transaction = await database.BeginTransactionAsync(Token);
        await Sets.RegisterAsync(
            transaction,
            set,
            new(["ana", "ben", "cyd"], 3, Message(), null),
            Token
        );
        await Sets.AddAsync(transaction, set, "ana", Value(), Token);

        using var statements = new PostgresStatements(database.ConnectionString);
        await Sets.AddAsync(transaction, set, "ben", Value(), Token);

        string read = Assert.Single(statements.All, text =>
            text.StartsWith("SELECT", StringComparison.Ordinal)
            && text.Contains("payload", StringComparison.Ordinal)
        );
        Assert.Contains("contributor_id = @contributor", read, StringComparison.Ordinal);
        await transaction.RollbackAsync(Token);
    }

    // Staging and registration only insert, so they keep the caller's isolation. The operations
    // that wait for another transaction decide on what it committed, which needs ReadCommitted.
    // Neither call on the set would close it, so only the set's own check can refuse them.
    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task SchedulingOperations_UnderAStricterIsolationLevel_AreRejectedOnlyIfTheyLock(
        IsolationLevel isolation
    )
    {
        await using var database = await CreateAsync();
        await using var transaction = await database.BeginTransactionAsync(isolation, Token);
        var key = Key();
        await Intents.StageAsync(transaction, key, Due, Message(), Token);
        var set = new ContributionSetKey(Scope, Guid.NewGuid(), Guid.NewGuid());
        await Sets.RegisterAsync(transaction, set, TwoRequired(), Token);

        await RefusedAsync(Intents.ReleaseAsync(transaction, Scope, Due, 1, Token));
        await RefusedAsync(Intents.SuppressAsync(transaction, key, Token));
        await RefusedAsync(
            Intents.SuppressPendingAsync(transaction, Scope, key.ScheduleId, 1, Token)
        );
        await RefusedAsync(DeleteClosedAsync(transaction, DateTimeOffset.UnixEpoch, 1));
        await RefusedAsync(Sets.AddAsync(transaction, set, "ana", Value(), Token));
        await RefusedAsync(Sets.TimeoutAsync(transaction, set, Due.AddMinutes(-1), Token));
        await transaction.CommitAsync(Token);
    }

    // No contribution call here reaches the outbox or the due intents: the set stays open, and the
    // new one has no timeout signal to stage. So only the call's own check can refuse it.
    [Fact]
    public async Task SchedulingOperations_BesideAnAmbientTransaction_AreRejected()
    {
        await using var database = await CreateAsync();
        await using var transaction = await database.BeginTransactionAsync(Token);
        var set = new ContributionSetKey(Scope, Guid.NewGuid(), Guid.NewGuid());
        await Sets.RegisterAsync(transaction, set, TwoRequired(), Token);
        using var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        foreach (
            var call in new Func<DbTransaction, Task>[]
            {
                tx => Intents.StageAsync(tx, Key(), Due, Message(), Token),
                tx => Intents.SuppressAsync(tx, Key(), Token),
                tx => Intents.SuppressPendingAsync(tx, Scope, Guid.NewGuid(), 1, Token),
                tx => Intents.ReleaseAsync(tx, Scope, Due, 1, Token),
                tx => DeleteClosedAsync(tx, DateTimeOffset.UnixEpoch, 1),
                tx =>
                    Sets.RegisterAsync(
                        tx,
                        new(Scope, Guid.NewGuid(), Guid.NewGuid()),
                        new(["ana"], 1, Message(), null),
                        Token
                    ),
                tx => Sets.AddAsync(tx, set, "ana", Value(), Token),
                tx => Sets.TimeoutAsync(tx, set, Due.AddMinutes(-1), Token),
            }
        )
            await Assert.ThrowsAsync<InvalidOperationException>(() => call(transaction));
    }

    [Fact]
    public void Registration_OfDueIntentsAndContributionSets_BindsBothOncePerStore()
    {
        var services = new ServiceCollection()
            .AddPostgresOutbox<Billing>(PostgresBilling.Outbox)
            .AddPostgresDueIntents<Billing>(PostgresScheduling.DueIntents, PostgresBilling.Outbox)
            .AddPostgresContributionSets<Billing>(
                PostgresScheduling.Sets,
                PostgresScheduling.Contributions
            );
        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        using var scope = provider.CreateScope();
        Assert.IsType<PostgresDueIntents<Billing>>(
            scope.ServiceProvider.GetRequiredService<IDueIntents<Billing>>()
        );
        Assert.IsType<PostgresContributionSets<Billing>>(
            scope.ServiceProvider.GetRequiredService<IContributionSets<Billing>>()
        );

        int registered = services.Count;
        Assert.Throws<InvalidOperationException>(() =>
            services.AddPostgresDueIntents<Billing>(
                PostgresScheduling.DueIntents,
                PostgresBilling.Outbox
            )
        );
        Assert.Throws<InvalidOperationException>(() =>
            services.AddPostgresContributionSets<Billing>(
                PostgresScheduling.Sets,
                PostgresScheduling.Contributions
            )
        );
        Assert.Equal(registered, services.Count);
    }

    [Fact]
    public void TableName_TooLongOrUsedForBothContributionTables_IsRejectedBeforeConnecting()
    {
        var truncated = new StorageTable("billing", new string('a', 64));
        var services = new ServiceCollection();
        foreach (
            var call in new Action[]
            {
                () => PostgresMessagingSchema.CreateDueIntentTableSql(truncated),
                () => PostgresMessagingSchema.CreateContributionTablesSql(truncated, truncated),
                () => services.AddPostgresDueIntents<Billing>(truncated, PostgresBilling.Outbox),
                () => services.AddPostgresDueIntents<Billing>(PostgresBilling.Outbox, truncated),
                () =>
                    services.AddPostgresContributionSets<Billing>(
                        PostgresScheduling.Sets,
                        truncated
                    ),
            }
        )
            Assert.Equal("table", Assert.Throws<ArgumentException>(call).ParamName);

        Assert.Equal(
            "contributions",
            Assert
                .Throws<ArgumentException>(() =>
                    PostgresMessagingSchema.CreateContributionTablesSql(
                        PostgresScheduling.Sets,
                        PostgresScheduling.Sets
                    )
                )
                .ParamName
        );
        Assert.Empty(services);
    }

    private static Task<int> DeleteClosedAsync(
        DbTransaction transaction,
        DateTimeOffset closedBefore,
        int batchSize
    ) =>
        PostgresDueIntentRetention.DeleteClosedBatchAsync(
            transaction,
            PostgresScheduling.DueIntents,
            Scope,
            closedBefore,
            batchSize,
            Token
        );

    private async Task<NpgsqlConnection> CreateAsync()
    {
        // The connection keeps its password, so a test can open another session like it.
        string connection = new NpgsqlConnectionStringBuilder(
            await postgres.CreateDatabaseAsync(Token)
        )
        {
            PersistSecurityInfo = true,
        }.ConnectionString;
        var database = await OpenAsync(connection);
        foreach (string statement in PostgresScheduling.Ddl)
            await ExecuteAsync(database, statement);

        return database;
    }

    private static async Task<NpgsqlConnection> OpenAsync(string connection)
    {
        var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        return session;
    }

    // Applies row security, which the owner's session bypasses, and opens a session as a new role
    // that holds every table privilege.
    private static async Task<NpgsqlConnection> OpenAsNewRoleAsync(
        NpgsqlConnection database,
        string rowSecurity
    )
    {
        string role = "restricted_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync(
            database,
            $"""
            CREATE ROLE "{role}" LOGIN PASSWORD 'restricted-proof';
            GRANT USAGE ON SCHEMA billing TO "{role}";
            GRANT SELECT, INSERT, UPDATE ON ALL TABLES IN SCHEMA billing TO "{role}";
            {rowSecurity}
            """
        );
        return await OpenAsync(
            new NpgsqlConnectionStringBuilder(database.ConnectionString)
            {
                Username = role,
                Password = "restricted-proof",
            }.ConnectionString
        );
    }

    private static async Task<long> CountAsync(NpgsqlConnection session, string table)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT count(*) FROM billing.{table}",
            session
        );
        return (long)(await command.ExecuteScalarAsync(Token))!;
    }

    private static async Task ExecuteAsync(NpgsqlConnection database, string sql)
    {
        await using var command = new NpgsqlCommand(sql, database);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static Task<InvalidOperationException> RefusedAsync(Task call) =>
        Assert.ThrowsAsync<InvalidOperationException>(() => call);

    private static DueIntentKey Key() => new(Scope, Guid.NewGuid(), Guid.NewGuid());

    private static ContributionValue Value() => new("answer", 1, JsonElement.Parse("1"));

    private static ContributionSetDefinition Definition() =>
        new(["ana"], 1, Message(), new(Due, Message(), Message()));

    // One contribution, or a timeout before Due, leaves this set open.
    private static ContributionSetDefinition TwoRequired() =>
        new(["ana", "ben"], 2, Message(), new(Due, Message(), Message()));

    private static OutgoingMessage Message(string? tenant = null) =>
        new(Guid.NewGuid(), "route", "name", 1, JsonElement.Parse("{}"), tenant);
}
