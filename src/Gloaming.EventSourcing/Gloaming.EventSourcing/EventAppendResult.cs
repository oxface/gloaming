namespace Gloaming.EventSourcing;

/// <summary>The stream version and recorded time of a batch that an append added to the caller's
/// unit of work.</summary>
/// <remarks>Nothing is saved yet: the caller saves and commits.</remarks>
/// <param name="Version">The stream version after the batch, which is the position of its last
/// event.</param>
/// <param name="RecordedAt">The UTC time stamped on every event of the batch: the store clock's
/// time, or the stream's previous append time when the clock is behind it, and in either case not
/// the commit time.</param>
public sealed record EventAppendResult(long Version, DateTimeOffset RecordedAt);
