namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>The columns of a stream's state row that the store reads and writes.</summary>
/// <remarks>There is one row per stream, and the state's shape is the consumer's. The row's mapped
/// primary key is its foreign key to the complete stream primary key, under property names that the
/// consumer chooses.</remarks>
public interface IInlineStateRecord
{
    /// <summary>The stream version that the state is for.</summary>
    long Version { get; set; }

    /// <summary>The UTC recorded time of the append that reached that version, not its commit
    /// time.</summary>
    DateTimeOffset RecordedAt { get; set; }
}
