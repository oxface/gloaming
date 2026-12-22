using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Auditing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Auditing.Postgres.Tests;

// What the shared behaviour can't state for every database: PostgreSQL's index definition and
// its JSONB storage.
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

    private async Task<string> SetupAsync()
    {
        string connection = await _provider.CreateDatabaseAsync(Token);
        await using var database = AuditDatabase.Open(_provider, connection);
        await database.Database.EnsureCreatedAsync(Token);
        return connection;
    }
}
