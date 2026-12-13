using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// Verifies <see cref="EntityState.Unchanged"/> participants against native stored values, for a
/// capability that keeps its evidence with each staged row instead of in a context lease.
/// </summary>
/// <remarks>
/// <para>
/// A row-keyed capability keeps its own association between a staged row and the context lease and
/// native transaction that staged it. Its save guard checks that association and its tracked rules
/// first, then passes the <see cref="EntityState.Unchanged"/> participants here. These methods check
/// no transaction and hold no state, so nothing latches. <see cref="ParticipationScope{TProposal}"/>
/// runs the same reads for capabilities that use <see cref="StagedParticipation{TProposal}"/>.
/// </para>
/// <para>
/// Each participant's row is found by key and every mapped column is selected, so the saving role
/// needs <c>SELECT</c> on all of them. Every property is compared with the entry's current value,
/// using the participant's <see cref="StoredParticipant.Comparison"/> before the default comparison
/// of <see cref="ParticipantValues"/>. A missing row fails.
/// </para>
/// </remarks>
public static class StoredParticipants
{
    /// <summary>Reads each participant's stored row with a native synchronous read and compares it.</summary>
    /// <param name="name">
    /// Names the capability in the failure message, for example <c>audit</c>.
    /// </param>
    /// <param name="unchanged">The participants to verify; each entry must be Unchanged.</param>
    /// <exception cref="ArgumentNullException"><paramref name="unchanged"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> is blank, or a participant or its entry is null or not Unchanged.
    /// Nothing is read.
    /// </exception>
    /// <exception cref="InvalidOperationException">A stored row is missing or doesn't match.</exception>
    public static void Verify(string name, IEnumerable<StoredParticipant> unchanged) =>
        Read(name, Require(name, unchanged));

    /// <summary>
    /// Verifies the participants as <see cref="Verify"/> does, with cancellable native asynchronous
    /// reads.
    /// </summary>
    /// <param name="name">Names the capability in the failure message, as for <see cref="Verify"/>.</param>
    /// <param name="unchanged">The participants to verify; each entry must be Unchanged.</param>
    /// <param name="cancellationToken">Cancels the stored reads.</param>
    /// <returns>A task that completes when every stored row matches.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="unchanged"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> is blank, or a participant or its entry is null or not Unchanged.
    /// Nothing is read.
    /// </exception>
    /// <exception cref="InvalidOperationException">A stored row is missing or doesn't match.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static async Task VerifyAsync(
        string name,
        IEnumerable<StoredParticipant> unchanged,
        CancellationToken cancellationToken = default
    )
    {
        var participants = Require(name, unchanged);
        cancellationToken.ThrowIfCancellationRequested();

        await ReadAsync(name, participants, cancellationToken);
    }

    internal static void Read(string name, IEnumerable<StoredParticipant> participants)
    {
        foreach (var participant in participants)
            RequireStored(name, participant, participant.Entry.GetDatabaseValues());
    }

    internal static async Task ReadAsync(
        string name,
        IEnumerable<StoredParticipant> participants,
        CancellationToken cancellationToken
    )
    {
        foreach (var participant in participants)
            RequireStored(
                name,
                participant,
                await participant.Entry.GetDatabaseValuesAsync(cancellationToken)
            );
    }

    private static List<StoredParticipant> Require(
        string name,
        IEnumerable<StoredParticipant> unchanged
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(unchanged);

        List<StoredParticipant> participants = [.. unchanged];
        foreach (var participant in participants)
        {
            if (participant?.Entry is null || participant.Entry.State != EntityState.Unchanged)
                throw new ArgumentException(
                    "Verify only Unchanged participants.",
                    nameof(unchanged)
                );
        }

        return participants;
    }

    private static void RequireStored(
        string name,
        StoredParticipant participant,
        PropertyValues? stored
    )
    {
        // Unchanged may be a genuine earlier save, premature acceptance or a rolled-back savepoint.
        if (
            stored is null
            || !ParticipantValues.Matches(
                stored,
                participant.Entry.CurrentValues,
                participant.Comparison
            )
        )
            throw new InvalidOperationException(
                $"An unchanged {name} participant must already match stored values in the original transaction."
            );
    }
}
