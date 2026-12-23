using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Auditing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Auditing.Postgres.Tests;

// What the shared behaviour can't state for every database: PostgreSQL's index definition, its
// JSONB storage and a session it ends.
public sealed class PostgresStorageTests(PostgreSqlFixture postgres)
{
    private readonly PostgreSqlDatabase _provider = new(postgres);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SubjectTimelineIndex_OnPostgres_CoversTenantSubjectTimeAndId()
    {
        string connection = await SetupAsync();
        await using var read = AuditDatabase.Open(_provider, connection);
        var index = await read
            .Database.SqlQueryRaw<string>(
                """
                SELECT indexdef AS "Value" FROM pg_indexes
                WHERE schemaname = 'operations' AND tablename = 'accepted_log'
                  AND indexname = 'ix_audit_subject_timeline'
                """
            )
            .SingleAsync(Token);
        Assert.Contains("(tenant_key, subject_type, subject_key, occurred_at, audit_id)", index);
    }

    [Fact]
    public async Task Details_AtTheDepthLimit_AreStoredWholeInPostgres()
    {
        string connection = await SetupAsync();
        var details = AuditConsumer.NestedArrays(64);
        await using (var database = AuditDatabase.Open(_provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry(details: details));
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var read = AuditDatabase.Open(_provider, connection);
        var rendered = await read
            .Database.SqlQueryRaw<int>(
                "SELECT octet_length(details::text) AS \"Value\" FROM operations.accepted_log"
            )
            .SingleAsync(Token);
        Assert.Equal(128, rendered);
    }

    // The shared retry case with Npgsql's own retry and a session the server really ended.
    [Fact]
    public async Task StagedAudit_OfAnAttemptWhoseSessionEnded_IsRejectedOnTheRetry()
    {
        string connection = await SetupAsync();
        var options = new DbContextOptionsBuilder<AuditDatabase>(
            AuditConsumer.Coordinated<AuditDatabase>(_provider, connection)
        ).UseNpgsql(npgsql => npgsql.EnableRetryOnFailure(1, TimeSpan.Zero, null));
        await using var database = new AuditDatabase(options.Options, _provider);
        database.Add(new BusinessRow { Id = Guid.NewGuid(), Name = "Changed once" });
        int attempts = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            database
                .Database.CreateExecutionStrategy()
                .ExecuteAsync(async () =>
                {
                    attempts++;
                    await using var transaction = await database.Database.BeginTransactionAsync(
                        Token
                    );
                    new EfAudit<AuditDatabase>(database).Stage(AuditConsumer.Entry());
                    if (attempts == 1)
                        await EndSessionAsync(connection, database);

                    await database.SaveChangesAsync(Token);
                    await transaction.CommitAsync(Token);
                })
        );

        Assert.Equal(2, attempts);
        await using var read = AuditDatabase.Open(_provider, connection);
        Assert.Empty(await read.Set<AuditRecord>().ToArrayAsync(Token));
        Assert.Empty(await read.Set<BusinessRow>().ToArrayAsync(Token));
    }

    // With a timeout, pg_terminate_backend returns true only once the backend has ended.
    private static async Task EndSessionAsync(string connection, AuditDatabase database)
    {
        int session = ((NpgsqlConnection)database.Database.GetDbConnection()).ProcessID;
        await using var other = new NpgsqlConnection(connection);
        await other.OpenAsync(Token);
        await using var terminate = new NpgsqlCommand(
            "SELECT pg_terminate_backend(@pid, 10000)",
            other
        );
        terminate.Parameters.AddWithValue("pid", session);
        Assert.True((bool)(await terminate.ExecuteScalarAsync(Token))!);
    }

    private async Task<string> SetupAsync()
    {
        string connection = await _provider.CreateDatabaseAsync(Token);
        await using var database = AuditDatabase.Open(_provider, connection);
        await database.Database.EnsureCreatedAsync(Token);
        return connection;
    }
}
