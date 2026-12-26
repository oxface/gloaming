namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>The columns of a stream header that the store reads and writes.</summary>
/// <remarks>Ownership and domain columns are the consumer's.</remarks>
public interface IEventStreamRecord
{
    /// <summary>The stream's ID.</summary>
    Guid Id { get; set; }

    /// <summary>The value that marks which store the stream belongs to.</summary>
    string StreamType { get; set; }

    /// <summary>The version of the stream's last event.</summary>
    long Version { get; set; }

    /// <summary>A value that every append and rebuild replaces, a rebuild at the same version
    /// included.</summary>
    Guid ConcurrencyStamp { get; set; }

    /// <summary>The UTC recorded time of the stream's first append.</summary>
    DateTimeOffset CreatedAt { get; set; }

    /// <summary>The UTC recorded time of the stream's last append.</summary>
    DateTimeOffset UpdatedAt { get; set; }
}
