using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.Inventory.StockPositions;

internal sealed class StockPositionStateRow : IInlineStateRecord
{
    private static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    public string OrganizationKey { get; set; } = null!;
    public Guid StreamId { get; set; }
    public long Version { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public JsonElement State { get; set; }

    // Refuses another definition's row and what is not a stock position. Stored quantities are not
    // judged by today's rules.
    internal StockPositionState ReadState()
    {
        // The number first: another definition's state need not have today's shape.
        if (
            State.Deserialize<BodyDefinition>(StateJson)?.Definition
            != StockPositionAggregate.StateDefinition
        )
            throw new InvalidDataException(
                "The stock-position write view has another definition; regenerate it."
            );

        var state = State.Deserialize<Body>(StateJson)!.State;
        if (
            state.StockItemId == Guid.Empty
            || state.StockingLocationId == Guid.Empty
            || string.IsNullOrWhiteSpace(state.BaseUnitCode)
        )
            throw new InvalidDataException("The stock-position write view has invalid state.");

        return state;
    }

    internal static StockPositionStateRow FromState(StockPositionState state) =>
        new() { State = Write(state) };

    internal static StockPositionStateRow FromState(
        string owner,
        Guid id,
        long version,
        DateTimeOffset recordedAt,
        StockPositionState state
    ) =>
        new()
        {
            OrganizationKey = owner,
            StreamId = id,
            Version = version,
            RecordedAt = recordedAt,
            State = Write(state),
        };

    private static JsonElement Write(StockPositionState state) =>
        JsonSerializer.SerializeToElement(
            new Body(StockPositionAggregate.StateDefinition, state),
            StateJson
        );

    private sealed record BodyDefinition(int Definition = 0);

    private sealed record Body(int Definition, StockPositionState State);
}
