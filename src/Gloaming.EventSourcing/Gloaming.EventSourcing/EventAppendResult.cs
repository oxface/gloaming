namespace Gloaming.EventSourcing;

/// <summary>Version and recorded time of a batch added to the caller's unit of work. Commit remains caller-owned.</summary>
/// <param name="Version">The proposed stream version, which is the position of the batch's last event.</param>
/// <param name="RecordedAt">UTC application append time stamped on every event in the batch, distinct from commit time.</param>
public sealed record EventAppendResult(long Version, DateTimeOffset RecordedAt);
