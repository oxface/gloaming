using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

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
/// Each participant's row is found by key. By default every mapped column is selected, so the saving
/// role needs <c>SELECT</c> on all of them; <see cref="StoredRead.KeyAndGenerated"/> selects only the
/// key and the generated scalar columns. Every selected property is compared with the entry's
/// current value, using the participant's <see cref="StoredParticipant.Comparison"/> before the default
/// comparison of <see cref="ParticipantValues"/>. A missing row fails.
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
    /// <paramref name="name"/> is blank, or a participant or its entry is null, not Unchanged or has an
    /// undefined <see cref="StoredParticipant.Read"/>. Nothing is read.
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
    /// <paramref name="name"/> is blank, or a participant or its entry is null, not Unchanged or has an
    /// undefined <see cref="StoredParticipant.Read"/>. Nothing is read.
    /// </exception>
    /// <exception cref="InvalidOperationException">A stored row is missing or doesn't match.</exception>
    /// <exception cref="OperationCanceledException">
    /// The token was cancelled before or between reads; a provider may instead report a read it
    /// cancels while the command runs with its own exception.
    /// </exception>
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
        {
            if (participant.Read == StoredRead.AllColumns)
                RequireStored(name, participant, participant.Entry.GetDatabaseValues());
            else
            {
                var selected = Selected(participant);
                RequireSelected(
                    name,
                    participant,
                    selected,
                    Query(participant, selected).FirstOrDefault()
                );
            }
        }
    }

    internal static async Task ReadAsync(
        string name,
        IEnumerable<StoredParticipant> participants,
        CancellationToken cancellationToken
    )
    {
        foreach (var participant in participants)
        {
            if (participant.Read == StoredRead.AllColumns)
                RequireStored(
                    name,
                    participant,
                    await participant.Entry.GetDatabaseValuesAsync(cancellationToken)
                );
            else
            {
                var selected = Selected(participant);
                RequireSelected(
                    name,
                    participant,
                    selected,
                    await Query(participant, selected).FirstOrDefaultAsync(cancellationToken)
                );
            }
        }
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
            if (
                participant?.Entry is null
                || participant.Entry.State != EntityState.Unchanged
                || !Enum.IsDefined(participant.Read)
            )
                throw new ArgumentException(
                    "Verify only Unchanged participants with a defined stored read.",
                    nameof(unchanged)
                );
        }

        return participants;
    }

    // The key, then every other property whose value the database generates.
    private static IProperty[] Selected(StoredParticipant participant)
    {
        var type = participant.Entry.Metadata;
        var key = type.FindPrimaryKey()!.Properties;
        return
        [
            .. key,
            .. type.GetProperties()
                .Where(property =>
                    property.ValueGenerated != ValueGenerated.Never && !key.Contains(property)
                ),
        ];
    }

    // Like EF's own GetDatabaseValues query: by key, untracked and without query filters, but
    // selecting only the given columns.
    private static IQueryable<object[]> Query(StoredParticipant participant, IProperty[] selected)
    {
        var entry = participant.Entry;
        var provider = entry.Context.GetService<IAsyncQueryProvider>();
        var row = Expression.Parameter(typeof(object), "row");
        Expression? match = null;
        foreach (var key in entry.Metadata.FindPrimaryKey()!.Properties)
        {
            // A captured value becomes a query parameter.
            var value = new StrongBox<object?>(entry.Property(key).CurrentValue);
            var equal = ExpressionExtensions.CreateEqualsExpression(
                row.CreateEFPropertyExpression(key),
                Expression.Convert(
                    Expression.Field(Expression.Constant(value), nameof(value.Value)),
                    key.ClrType
                )
            );
            match = match is null ? equal : Expression.AndAlso(match, equal);
        }

        var values = Expression.NewArrayInit(
            typeof(object),
            selected.Select(property =>
                Expression.Convert(row.CreateEFPropertyExpression(property), typeof(object))
            )
        );
        return provider
            .CreateQuery<object>(new EntityQueryRootExpression(provider, entry.Metadata))
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(Expression.Lambda<Func<object, bool>>(match!, row))
            .Select(Expression.Lambda<Func<object, object[]>>(values, row));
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
            throw Mismatch(name);
    }

    private static void RequireSelected(
        string name,
        StoredParticipant participant,
        IProperty[] selected,
        object?[]? stored
    )
    {
        if (stored is null)
            throw Mismatch(name);

        for (int index = 0; index < selected.Length; index++)
        {
            var property = selected[index];
            if (
                !ParticipantValues.Matches(
                    property,
                    stored[index],
                    participant.Entry.CurrentValues[property],
                    participant.Comparison
                )
            )
                throw Mismatch(name);
        }
    }

    private static InvalidOperationException Mismatch(string name) =>
        new(
            $"An unchanged {name} participant must already match stored values in the original transaction."
        );
}
