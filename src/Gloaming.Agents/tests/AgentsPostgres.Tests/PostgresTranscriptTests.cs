using Gloaming.Agents.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Agents.Postgres.Tests;

public sealed class PostgresTranscriptTests(PostgreSqlFixture postgres)
    : TranscriptBehaviour(new PostgreSqlDatabase(postgres))
{
    // PostgreSQL compares text exactly by default.
    [Theory]
    [MemberData(nameof(OtherSpellings))]
    public async Task TranscriptEntry_ReadByAKeyOfOtherCaseOrTrailingSpaces_IsNotFound(
        string partition,
        string conversation
    ) => Assert.Empty(await EntryReadByAsync(partition, conversation));
}
