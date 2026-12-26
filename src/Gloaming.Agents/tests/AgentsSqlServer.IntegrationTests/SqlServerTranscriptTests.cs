using Gloaming.Agents.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Agents.SqlServer.IntegrationTests;

public sealed class SqlServerTranscriptTests(SqlServerFixture sqlServer)
    : TranscriptBehaviour(new SqlServerDatabase(sqlServer))
{
    // SQL Server's default collation ignores case, and its = ignores trailing spaces under every
    // collation, so keys that differ only so read one scope.
    [Theory]
    [MemberData(nameof(OtherSpellings))]
    public async Task TranscriptEntry_ReadByAKeyOfOtherCaseOrTrailingSpaces_IsFound(
        string partition,
        string conversation
    ) => Assert.Single(await EntryReadByAsync(partition, conversation));
}
