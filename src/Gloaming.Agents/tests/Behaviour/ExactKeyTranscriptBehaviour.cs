using Gloaming.Tests.Infrastructure;

namespace Gloaming.Agents.Behaviour;

// The transcript on a database whose default collation compares text exactly. SQL Server's doesn't:
// its suite derives TranscriptBehaviour and has its own case of what another spelling finds.
public abstract class ExactKeyTranscriptBehaviour(TestDatabase provider)
    : TranscriptBehaviour(provider)
{
    [Theory]
    [MemberData(nameof(OtherSpellings))]
    public async Task TranscriptEntry_ReadByAKeyOfOtherCaseOrTrailingSpaces_IsNotFound(
        string partition,
        string conversation
    ) => Assert.Empty(await EntryReadByAsync(partition, conversation));
}
