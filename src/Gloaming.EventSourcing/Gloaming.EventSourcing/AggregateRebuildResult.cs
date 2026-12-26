namespace Gloaming.EventSourcing;

/// <summary>The version and time of the stream whose state a rebuild saved.</summary>
/// <remarks>After <see cref="IAggregateRebuilder{TAggregate}.RebuildAsync"/> the caller still has
/// to commit.</remarks>
/// <param name="Version">The stream version whose replayed state the rebuild saved.</param>
/// <param name="RecordedAt">The UTC time that the last replayed event was recorded.</param>
public sealed record AggregateRebuildResult(long Version, DateTimeOffset RecordedAt);
