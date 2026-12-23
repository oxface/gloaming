using System.Data.Common;

namespace Gloaming.EventSourcing;

/// <summary>One projection's output generation and the retained identity of the reducer that
/// writes it.</summary>
public sealed class ProjectionGeneration
{
    /// <summary>The most characters a projection name, generation or definition holds.</summary>
    /// <remarks>Policy, the same on every database.</remarks>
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

/// <summary>The outcome of one projection turn. Failures and cancellation are thrown.</summary>
public enum ProjectionTurnStatus
{
    /// <summary>The turn advanced the checkpoint, with the output of the page it read; that page
    /// is empty when the turn only passed positions without events, as the first turn on an empty
    /// feed does. On the caller's transaction, commit it to keep both.</summary>
    Applied = 1,

    /// <summary>No events remained through the observed head and the checkpoint was already at
    /// it: the turn wrote nothing and needs no commit.</summary>
    NoWork = 2,

    /// <summary>The generation lock is held by another turn or activation; no reducer ran and
    /// nothing was written.</summary>
    Busy = 3,
}

/// <summary>The outcome of one projection turn and the page it read.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Page">The page the turn read when it ends <see cref="ProjectionTurnStatus.Applied"/> or <see cref="ProjectionTurnStatus.NoWork"/>; otherwise null.</param>
/// <param name="CleanupFailure">For a turn that owns its transaction, what disposing the transaction or scope threw after an acknowledged commit, which it does not undo; otherwise null.</param>
public sealed record ProjectionTurnResult(
    ProjectionTurnStatus Status,
    FeedPage? Page = null,
    Exception? CleanupFailure = null
);

/// <summary>The outcome of one generation activation. Failures and cancellation are
/// thrown.</summary>
public enum ActivationStatus
{
    /// <summary>The active pointer now names the candidate. On the caller's transaction, commit it
    /// to keep the change.</summary>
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
}

/// <summary>The outcome of one generation activation.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="CleanupFailure">For an activation that owns its transaction, what disposing the transaction or scope threw after an acknowledged commit, which it does not undo; otherwise null.</param>
public sealed record ActivationResult(ActivationStatus Status, Exception? CleanupFailure = null);
