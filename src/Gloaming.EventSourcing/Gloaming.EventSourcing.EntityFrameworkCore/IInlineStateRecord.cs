namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>
/// Technical metadata of one inline row per stream; state shape remains consumer-owned. The row's
/// mapped primary key is its foreign key to the complete stream primary key, under
/// consumer-selected property names; the library reads and fills it through the native model.
/// </summary>
public interface IInlineStateRecord
{
    /// <summary>The stream or inline-state version represented by this record.</summary>
    long Version { get; set; }

    /// <summary>UTC application append time, distinct from commit time.</summary>
    DateTimeOffset RecordedAt { get; set; }
}
