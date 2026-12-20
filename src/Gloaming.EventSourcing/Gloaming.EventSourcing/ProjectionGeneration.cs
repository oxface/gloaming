using System.Data.Common;

namespace Gloaming.EventSourcing;

/// <summary>One projection's output generation and the retained identity of the reducer that
/// writes it.</summary>
public sealed class ProjectionGeneration
{
    /// <summary>The most characters a projection name, generation or definition holds.</summary>
    public const int MaxIdentityLength = 256;

    /// <summary>Selects a fresh output generation and its retained reducer identity.</summary>
    /// <param name="name">Stable projection identity.</param>
    /// <param name="generation">Unique retained output and checkpoint generation, never
    /// reused.</param>
    /// <param name="definitionId">Consumer-attested compatibility identity of the reducer and its
    /// output format.</param>
    /// <exception cref="ArgumentException">A value is blank, longer than 256 characters or
    /// contains NUL.</exception>
    public ProjectionGeneration(string name, string generation, string definitionId)
    {
        Identity(name);
        Identity(generation);
        Identity(definitionId);

        Name = name;
        Generation = generation;
        DefinitionId = definitionId;
    }

    /// <summary>Stable projection identity.</summary>
    public string Name { get; }

    /// <summary>Unique retained output and checkpoint generation, never reused.</summary>
    public string Generation { get; }

    /// <summary>Consumer-attested compatibility identity of this reducer and output format.</summary>
    public string DefinitionId { get; }

    internal static void Identity(
        string value,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))]
            string? paramName = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);

        if (value.Length > MaxIdentityLength || value.Contains('\0'))
            throw new ArgumentException(
                "Use a nonempty ordinal identity of at most 256 characters without NUL.",
                paramName
            );
    }
}

/// <summary>
/// A consumer-owned reducer that writes one feed page's output for a projection generation, on
/// the turn's transaction. <see cref="EventFeed.ProjectNextAsync"/> calls it and states what it
/// may write; it can run again after a rollback.
/// </summary>
public interface IProjection
{
    /// <summary>Writes the output of one page's events, qualified by <paramref name="generation"/>.</summary>
    /// <param name="transaction">The turn's transaction; write only through it.</param>
    /// <param name="generation">The output generation being written, <see cref="ProjectionGeneration.Generation"/>.</param>
    /// <param name="page">The page of events read in the turn's transaction.</param>
    /// <param name="cancellationToken">Cancels the turn before it returns.</param>
    Task ApplyAsync(
        DbTransaction transaction,
        string generation,
        FeedPage page,
        CancellationToken cancellationToken
    );
}

/// <summary>The outcome of one projection turn.</summary>
/// <remarks>
/// A turn on the caller's transaction (<see cref="EventFeed.ProjectNextAsync"/>) returns
/// <see cref="Applied"/>, <see cref="NoWork"/> or <see cref="Busy"/> and throws otherwise. A turn
/// that owns its transaction, such as the EF projection runner, also reports
/// <see cref="Failed"/>, <see cref="Cancelled"/> and <see cref="Indeterminate"/>.
/// </remarks>
public enum ProjectionTurnStatus
{
    /// <summary>The turn advanced the checkpoint, with the output of the page it read; that page
    /// is empty when the turn only passed positions without events, as the first turn on an empty
    /// feed does. Commit the transaction to keep both.</summary>
    Applied = 1,

    /// <summary>No events remained through the observed head and the checkpoint was already at
    /// it: the turn wrote nothing and needs no commit.</summary>
    NoWork = 2,

    /// <summary>The generation lock is held by another turn or activation; no reducer ran and
    /// nothing was written.</summary>
    Busy = 3,

    /// <summary>A failure before commit stopped the owned turn; inspect the error.</summary>
    Failed = 4,

    /// <summary>Requested cancellation stopped the owned turn before commit began.</summary>
    Cancelled = 5,

    /// <summary>The owned commit began without acknowledgment; fresh retained state decides
    /// recovery.</summary>
    Indeterminate = 6,
}

/// <summary>The outcome of one projection turn and the page it read.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Page">The page the turn read when it ends <see cref="ProjectionTurnStatus.Applied"/> or <see cref="ProjectionTurnStatus.NoWork"/>; otherwise null.</param>
/// <param name="Error">For an owned turn, the failure behind a failed, cancelled or indeterminate outcome, combined with any cleanup failure; an acknowledged commit can carry only a cleanup failure. Always null on the caller's transaction.</param>
public sealed record ProjectionTurnResult(
    ProjectionTurnStatus Status,
    FeedPage? Page = null,
    Exception? Error = null
);

/// <summary>The outcome of one generation activation.</summary>
/// <remarks>
/// Activation on the caller's transaction (<see cref="EventFeed.ActivateAsync"/>) returns
/// <see cref="Activated"/>, <see cref="AlreadyActive"/>, <see cref="NotCaughtUp"/>,
/// <see cref="Conflict"/> or <see cref="Busy"/> and throws otherwise. An activation that owns its
/// transaction also reports <see cref="Failed"/>, <see cref="Cancelled"/> and
/// <see cref="Indeterminate"/>.
/// </remarks>
public enum ActivationStatus
{
    /// <summary>The active pointer now names the candidate. Commit the transaction to keep it.</summary>
    Activated = 1,

    /// <summary>The candidate was already active; nothing was written.</summary>
    AlreadyActive = 2,

    /// <summary>The candidate still has retained events to consume; nothing was written.</summary>
    NotCaughtUp = 3,

    /// <summary>The active pointer differs from the expected one; nothing was written.</summary>
    Conflict = 4,

    /// <summary>The candidate's generation lock is held by a turn or another activation; nothing
    /// was written.</summary>
    Busy = 5,

    /// <summary>A failure before commit stopped the owned activation; inspect the error.</summary>
    Failed = 6,

    /// <summary>Requested cancellation stopped the owned activation before commit began.</summary>
    Cancelled = 7,

    /// <summary>The owned commit began without acknowledgment; inspect the current pointer.</summary>
    Indeterminate = 8,
}

/// <summary>The outcome of one generation activation.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Error">For an owned activation, the failure behind a failed, cancelled or indeterminate outcome, combined with any cleanup failure; an acknowledged commit can carry only a cleanup failure. Always null on the caller's transaction.</param>
public sealed record ActivationResult(ActivationStatus Status, Exception? Error = null);
