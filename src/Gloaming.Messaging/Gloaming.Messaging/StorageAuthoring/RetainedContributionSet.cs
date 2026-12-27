using System.Text.Json;

namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>The stored values of one contribution set, as the
/// <see cref="ContributionSets{TStore}"/> steps write and read them.</summary>
/// <remarks>The JSON values are opaque text in a format Gloaming owns. A step that reads them from
/// a column that re-renders JSON removes the whitespace the database added.</remarks>
/// <param name="Expected">The expected contributors and required count, as JSON.</param>
/// <param name="Completion">The completion notice, as JSON.</param>
/// <param name="DueAt">The timeout's due instant, or null without a timeout.</param>
/// <param name="TimeoutSignal">The timeout signal, as JSON, or null without a timeout.</param>
/// <param name="TimeoutOutcome">The timeout outcome, as JSON, or null without a timeout.</param>
/// <param name="State">The stored state.</param>
public sealed record RetainedContributionSet(
    string Expected,
    string Completion,
    DateTimeOffset? DueAt,
    string? TimeoutSignal,
    string? TimeoutOutcome,
    ContributionSetState State
)
{
    /// <summary>Describes the set without its contributors or stored messages.</summary>
    /// <returns>The state and due instant.</returns>
    public override string ToString() =>
        $"{nameof(RetainedContributionSet)} {{ {nameof(State)} = {State}, {nameof(DueAt)} = {DueAt} }}";

    private const string Invalid = "The retained contribution set is invalid.";

    internal static RetainedContributionSet From(ContributionSetDefinition definition) =>
        new(
            JsonSerializer.Serialize(
                new ExpectedSet(1, definition.Expected.ToArray(), definition.Required)
            ),
            ContributionEnvelope.Write(definition.Completion),
            definition.Timeout?.DueAt,
            definition.Timeout is null
                ? null
                : ContributionEnvelope.Write(definition.Timeout.Signal),
            definition.Timeout is null
                ? null
                : ContributionEnvelope.Write(definition.Timeout.Outcome),
            ContributionSetState.Open
        );

    // Every rebuild failure is InvalidDataException; the decoder's or a constructor's own error is
    // the inner exception.
    internal ContributionSetDefinition Rebuild()
    {
        try
        {
            var expected = JsonSerializer.Deserialize<ExpectedSet>(Expected);
            if (
                expected?.Protocol != 1
                || expected.Identities is null
                || !Enum.IsDefined(State)
                || (DueAt is null) != (TimeoutSignal is null)
                || (DueAt is null) != (TimeoutOutcome is null)
            )
                throw new InvalidDataException(Invalid);

            return new(
                expected.Identities,
                expected.Required,
                ContributionEnvelope.Read(Completion),
                DueAt is { } due
                    ? new(
                        due,
                        ContributionEnvelope.Read(TimeoutSignal!),
                        ContributionEnvelope.Read(TimeoutOutcome!)
                    )
                    : null
            );
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            throw new InvalidDataException(Invalid, error);
        }
    }

    private sealed record ExpectedSet(int Protocol, string[]? Identities, int Required);
}
