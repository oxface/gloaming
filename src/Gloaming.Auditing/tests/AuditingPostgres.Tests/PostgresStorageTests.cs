using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Auditing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Auditing.Postgres.Tests;

// What the shared behaviour can't state for every database: PostgreSQL's index definition, its
// canonical JSONB rendering and its B-tree entry limit.
public sealed class PostgresStorageTests(PostgreSqlFixture postgres)
{
    private readonly PostgreSqlDatabase _provider = new(postgres);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheSubjectTimelineIndexCoversTenantSubjectTimeAndIdentity()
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

    [Theory]
    [InlineData("depth")]
    [InlineData("size")]
    public async Task DetailsAtTheAdmissionLimitsRenderAsJsonbOfTheAdmittedSize(string limit)
    {
        string connection = await SetupAsync();
        var details =
            limit == "depth"
                ? AuditConsumer.NestedArrays(64)
                : AuditConsumer.CanonicalBytes(1024 * 1024);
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
        Assert.Equal(limit == "depth" ? 128 : 1024 * 1024, rendered);
    }

    // The widest admitted text, 256 code units of three-byte UTF-8 in every text column, fits
    // the subject-timeline index, which holds three of them: 2,304 bytes of the 2,704-byte
    // B-tree entry limit.
    [Fact]
    public async Task TheWidestIndexedTextFitsTheBTreeEntryLimit()
    {
        string connection = await SetupAsync();
        // Distinct CJK ideographs, so the indexed values do not compress below the limit.
        string widest = string.Create(256, 0, (characters, _) =>
        {
            for (int index = 0; index < characters.Length; index++)
                characters[index] = (char)(0x4E00 + (index * 7919 % 20000));
        });
        await using (var database = AuditDatabase.Open(_provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            new EfAudit<AuditDatabase>(database).Stage(
                new AuditEntry(
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    new ActorContext(Actor.Anonymous),
                    widest,
                    widest,
                    widest,
                    widest,
                    widest,
                    1,
                    JsonSerializer.SerializeToElement(new { version = 1 }),
                    widest,
                    widest
                )
            );
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using var read = AuditDatabase.Open(_provider, connection);
        Assert.Equal(
            2304,
            await read
                .Database.SqlQueryRaw<int>(
                    """
                    SELECT octet_length(tenant_key) + octet_length(subject_type)
                        + octet_length(subject_key) AS "Value"
                    FROM operations.accepted_log
                    """
                )
                .SingleAsync(Token)
        );
    }

    private async Task<string> SetupAsync()
    {
        string connection = await _provider.CreateDatabaseAsync(Token);
        await using var database = AuditDatabase.Open(_provider, connection);
        await database.Database.EnsureCreatedAsync(Token);
        return connection;
    }
}
