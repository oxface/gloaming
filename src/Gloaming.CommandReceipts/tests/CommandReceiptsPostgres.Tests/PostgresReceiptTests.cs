using System.Data;
using System.Text;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.CommandReceipts.Postgres.Tests;

// What only the PostgreSQL store does: the advisory-lock frame, its isolation and text rules,
// its identifier limit, and an EF caller passing the context's transaction.
public sealed class PostgresReceiptTests(PostgreSqlFixture postgres)
{
    private const string IdentifierRule =
        "Use a nonblank PostgreSQL identifier of at most 63 UTF-8 bytes with no NUL character.";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> AcceptedNames =>
        [new string('a', 63), new string('é', 31) + "a"];

    public static TheoryData<string> RejectedNames =>
        [new string('a', 64), new string('é', 32), "receipts\0shadow", "", "   ", "\t\u00A0"];

    [Fact]
    public async Task V1LockValue_HeldByAnotherTransaction_BlocksAcquireUntilCommit()
    {
        var harness = new PostgresHarness(postgres);
        await harness.CreateDatabaseAsync(Token);
        var store = new PostgresCommandReceipts("deployment", "logical_actions");
        await using var holder = new NpgsqlConnection(harness.ConnectionString);
        await holder.OpenAsync(Token);
        await using (var schema = new NpgsqlCommand("CREATE SCHEMA deployment", holder))
            await schema.ExecuteNonQueryAsync(Token);
        await using (var table = new NpgsqlCommand(store.CreateTableSql(), holder))
            await table.ExecuteNonQueryAsync(Token);

        await using var held = await holder.BeginTransactionAsync(Token);
        // The current V1 frame from the package README, calculated independently of the library:
        // deployment, logical_actions, admitted-tenant, publish and the ID below.
        await using (
            var command = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(-2187035804754743166::bigint)",
                holder,
                held
            )
        )
            await command.ExecuteNonQueryAsync(Token);

        await using var connection = new NpgsqlConnection(harness.ConnectionString);
        await connection.OpenAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(Token);
        var acquiring = store.AcquireAsync(
            transaction,
            new("admitted-tenant", "publish", Guid.Parse("1d700000-0000-0000-0000-000000000001")),
            "input",
            Token
        );
        var waiting = PostgresHarness.WaitForLockWaiterAsync(harness.ConnectionString, Token);
        Assert.Same(waiting, await Task.WhenAny(acquiring, waiting));
        await waiting;
        await held.CommitAsync(Token);
        Assert.Null(await acquiring);
    }

    [Fact]
    public async Task WaitingAttempt_WhenCancelled_IsAbortedWhileTheHolderStillCommits()
    {
        var harness = new PostgresHarness(postgres);
        await harness.CreateDatabaseAsync(Token);
        var store = PostgresHarness.Store;
        var key = Key();
        await using var holder = await harness.OpenAsync(Token);
        await using var held = await holder.BeginTransactionAsync(Token);
        Assert.Null(await store.AcquireAsync(held, key, "input", Token));

        await using (var waiter = await harness.OpenAsync(Token))
        {
            await using var waiting = await waiter.BeginTransactionAsync(Token);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var acquiring = store.AcquireAsync(waiting, key, "input", cancel.Token);
            await PostgresHarness.WaitForLockWaiterAsync(harness.ConnectionString, Token);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquiring);

            // PostgreSQL aborted the waiter's transaction, so it cannot retain either.
            var aborted = await Assert.ThrowsAsync<PostgresException>(() =>
                store.RetainAsync(waiting, key, "input", new(1, "waiter"), Token)
            );
            Assert.Equal(PostgresErrorCodes.InFailedSqlTransaction, aborted.SqlState);
        }

        await store.RetainAsync(held, key, "input", new(1, "held"), Token);
        await held.CommitAsync(Token);

        await using var connection = await harness.OpenAsync(Token);
        await using var replay = await connection.BeginTransactionAsync(Token);
        Assert.Equal(
            new CommandReceiptContent(1, "held"),
            await store.AcquireAsync(replay, key, "input", Token)
        );
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task Transaction_AtRepeatableReadOrSerializable_IsRejectedOnAcquire(
        IsolationLevel isolation
    )
    {
        var harness = new PostgresHarness(postgres);
        await harness.CreateDatabaseAsync(Token);
        await using var connection = await harness.OpenAsync(Token);
        await using var transaction = await connection.BeginTransactionAsync(isolation, Token);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresHarness.Store.AcquireAsync(transaction, Key(), "input", Token)
        );
        Assert.Equal("Acquire a command receipt in a ReadCommitted transaction.", error.Message);
    }

    [Theory]
    [MemberData(nameof(AcceptedNames))]
    public void Identifier_Of63Utf8Bytes_IsAccepted(string name)
    {
        Assert.Equal(63, Encoding.UTF8.GetByteCount(name));

        Assert.Contains(
            new NpgsqlCommandBuilder().QuoteIdentifier(name),
            new PostgresCommandReceipts(name, name).CreateTableSql(),
            StringComparison.Ordinal
        );
    }

    [Theory]
    [MemberData(nameof(RejectedNames))]
    public void Identifier_BlankOver63Utf8BytesOrWithNul_IsRejected(string name)
    {
        AssertRule("schema", () => new PostgresCommandReceipts(name));
        AssertRule("table", () => new PostgresCommandReceipts("receipts", name));
    }

    [Fact]
    public async Task Receipt_FromAnEfCaller_CommitsAndRollsBackWithTheSavedChanges()
    {
        var harness = new PostgresHarness(postgres);
        await harness.CreateDatabaseAsync(Token);
        var key = Key();
        foreach (bool commit in new[] { false, true })
        {
            await using var database = new EffectDatabase(harness.ConnectionString);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var native = transaction.GetDbTransaction();
            Assert.Null(await PostgresHarness.Store.AcquireAsync(native, key, "input", Token));
            database.Add(new Effect { Id = Guid.NewGuid().ToString("D") });
            await database.SaveChangesAsync(Token);
            await PostgresHarness.Store.RetainAsync(native, key, "input", new(1, "saved"), Token);
            if (commit)
                await transaction.CommitAsync(Token);
            else
                await transaction.RollbackAsync(Token);
        }

        await using var connection = await harness.OpenAsync(Token);
        await using var replay = await connection.BeginTransactionAsync(Token);
        Assert.Equal(
            new CommandReceiptContent(1, "saved"),
            await PostgresHarness.Store.AcquireAsync(replay, key, "input", Token)
        );
        await using var count = new NpgsqlCommand(
            "SELECT count(*) FROM effects",
            (NpgsqlConnection)connection,
            (NpgsqlTransaction)replay
        );
        Assert.Equal(1L, await count.ExecuteScalarAsync(Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void FormatVersion_ZeroOrNegative_IsRejected(int version) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new CommandReceiptContent(version, "r"));

    [Fact]
    public void KeyOrResult_WithAnEmptyNulOrOverlongKeyPartOrNullPayload_IsRejectedOnConstruction()
    {
        Assert.Equal("scopeKey", KeyRejection("", "publish"));
        Assert.Equal("operation", KeyRejection("scope", ""));
        Assert.Equal("scopeKey", KeyRejection(new string('a', 257), "publish"));
        Assert.Equal("operation", KeyRejection("scope", new string('a', 129)));
        Assert.Equal("scopeKey", KeyRejection("scope\0", "publish"));
        Assert.Equal(
            "operationId",
            Assert
                .Throws<ArgumentOutOfRangeException>(() =>
                    new CommandReceiptKey("scope", "publish", Guid.Empty)
                )
                .ParamName
        );
        Assert.Equal(
            "payload",
            Assert
                .Throws<ArgumentNullException>(() => new CommandReceiptContent(1, null!))
                .ParamName
        );
    }

    // SQL Server ignores trailing spaces when it compares nvarchar, Npgsql refuses an unpaired
    // surrogate and Microsoft.Data.Sqlite replaces it, so no key may carry either.
    public static TheoryData<string> UnstorableKeyText =>
        ["trailing-space", "unpaired-high", "unpaired-low", "reversed-pair"];

    [Theory]
    [MemberData(nameof(UnstorableKeyText))]
    public void KeyText_WithATrailingSpaceOrUnpairedSurrogate_IsRejected(string name)
    {
        string text = name switch
        {
            "trailing-space" => "tenant ",
            "unpaired-high" => "tenant\uD800",
            "unpaired-low" => "\uDC00tenant",
            _ => "tenant\uDC00\uD800",
        };

        Assert.Equal("scopeKey", KeyRejection(text, "publish"));
        Assert.Equal("operation", KeyRejection("tenant", text));
        Assert.Equal(
            " leading\uD83D\uDE00",
            new CommandReceiptKey(" leading\uD83D\uDE00", "publish ok", Guid.NewGuid()).ScopeKey
        );
    }

    // The exact type and the parameter the key names, so a refusal of the other field or for
    // another reason cannot pass.
    private static string? KeyRejection(string scopeKey, string operation) =>
        Assert
            .Throws<ArgumentException>(() =>
                new CommandReceiptKey(scopeKey, operation, Guid.NewGuid())
            )
            .ParamName;

    private static CommandReceiptKey Key() => new("tenant-a", "publish", Guid.NewGuid());

    private static void AssertRule(string parameter, Func<object> configure)
    {
        var error = Assert.Throws<ArgumentException>(configure);
        Assert.Equal(parameter, error.ParamName);
        Assert.Equal(new ArgumentException(IdentifierRule, parameter).Message, error.Message);
    }

    private sealed class EffectDatabase(string connection) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseNpgsql(connection);

        protected override void OnModelCreating(ModelBuilder model)
        {
            var effect = model.Entity<Effect>().ToTable("effects");
            effect.HasKey(row => row.Id);
            effect.Property(row => row.Id).HasColumnName("id");
        }
    }

    private sealed class Effect
    {
        public string Id { get; set; } = "";
    }
}
