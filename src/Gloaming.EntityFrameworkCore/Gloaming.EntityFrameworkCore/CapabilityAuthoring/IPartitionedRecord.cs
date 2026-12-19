namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// An append-only record that belongs to one partition, named by a storage key. The
/// <see cref="PartitionedRecords"/> save rules apply to every tracked record of this type.
/// </summary>
public interface IPartitionedRecord
{
    /// <summary>The storage key of the partition the record belongs to.</summary>
    string PartitionKey { get; }
}
