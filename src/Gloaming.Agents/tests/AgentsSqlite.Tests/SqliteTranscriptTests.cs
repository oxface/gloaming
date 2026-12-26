using Gloaming.Agents.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Agents.Sqlite.Tests;

public sealed class SqliteTranscriptTests(SqliteFixture sqlite)
    : TranscriptBehaviour(new SqliteDatabase(sqlite))
{
    // SQLite compares text exactly by default.
    [Theory]
    [MemberData(nameof(OtherSpellings))]
    public async Task TranscriptEntry_ReadByAKeyOfOtherCaseOrTrailingSpaces_IsNotFound(
        string partition,
        string conversation
    ) => Assert.Empty(await EntryReadByAsync(partition, conversation));
}
