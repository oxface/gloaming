namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>An append-only record that belongs to one partition, named by a storage key.</summary>
/// <remarks>The <see cref="PartitionedRecords"/> save rules apply to every tracked record of this
/// type.</remarks>
public interface IPartitionedRecord
{
    /// <summary>The storage key of the partition the record belongs to.</summary>
    string PartitionKey { get; }
}
