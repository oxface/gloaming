namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>The stored values of one recurring generation, as a store reads and writes
/// them.</summary>
/// <param name="Definition">The calendar and missed-occurrence policy as text, compared
/// exactly and never changed.</param>
/// <param name="Progress">How far the generation is planned, as JSON text.</param>
/// <param name="State">Whether the generation can be planned.</param>
public sealed record RetainedRecurringIntent(
    string Definition,
    string Progress,
    RecurringIntentState State
)
{
    /// <summary>Describes the generation without its progress.</summary>
    /// <returns>The state and definition.</returns>
    public override string ToString() =>
        $"{nameof(RetainedRecurringIntent)} {{ {nameof(State)} = {State}, {nameof(Definition)} = {Definition} }}";
}
