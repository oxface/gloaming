# Gloaming.Events.Serialization

Writes events as JSON under names and schema versions that you register, and reads old versions through upcasters.

## When to use it

- You store events or commands as JSON for longer than your C# types stay the same.
- The stored name must not depend on a CLR type name.

It works for the payloads of an event store, for messages, or for any other stored JSON. Nothing in Gloaming requires
it.

## Install

```bash
dotnet add package Gloaming.Events.Serialization
```

It brings no other package.

## Example

```csharp
public interface IStockEvent;
public sealed record StockOpened(string Unit) : IStockEvent;
public sealed record StockReceived(decimal ReceivedQuantity, string? DeliveryReference = null) : IStockEvent;

var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
};
var codec = new JsonEventCodec<IStockEvent>(
    options,
    [
        EventRegistration<IStockEvent>.For<StockOpened>("inventory.stock.opened", 1),
        EventRegistration<IStockEvent>.For<StockReceived>("inventory.stock.received", 2),
    ],
    [new ReceivedV1ToV2()]); // see Upcasting

SerializedEvent stored = codec.Serialize(new StockReceived(5));
IStockEvent decoded = codec.Deserialize(stored.EventName, stored.SchemaVersion, stored.Payload);
```

## Guides

- [Registrations](#registrations), [options](#options-are-yours) and [errors](#errors).
- [Upcasting](#upcasting): read a stored version that no type has any more.
- [Schema compatibility of messages](../../Gloaming.Messaging/docs/schema-compatibility.md): queued messages and the
  order of a rollout.

## Registrations

- **Each concrete type has one name and version** in a codec, and each name and version one type. A conflict throws
  `ArgumentException` from the constructor.
- **Names are kept as you wrote them** and compared exactly, with case. A name is not blank and a version is at least
  1.
- **The runtime type decides** what `Serialize` writes, also when you pass the event as its interface. A type that
  isn't registered throws `InvalidOperationException`; a registered base type doesn't stand in for it.
- **`Deserialize` needs the exact name and version,** or an upcaster for it. It never takes the nearest version.

The result of `Serialize` holds the name, the version and a `JsonElement` that you don't need to dispose anything for.
`SerializedEvent` is a plain record: it checks nothing that you put into it yourself.

## Options are yours

Your `JsonSerializerOptions` decide naming, enums, converters, unknown members and which members are required; the
codec checks no business rule. See
[required members](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/required-properties)
and
[nullable annotations](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/nullable-annotations).
The codec copies the options and registrations, so later changes to them have no effect. It shares your converters and
resolvers. When those can be used concurrently, so can the codec, and one instance is enough for the application.

## Errors

| Exception from `Deserialize` | When |
| --- | --- |
| `EventDecodingException`, `Reason` `UnknownEvent` = 1 | The name and version have no registration and no upcaster. |
| `EventDecodingException`, `Reason` `InvalidPayload` = 2 | The payload is undefined, decodes to null, or `System.Text.Json` refused it with `JsonException`; or an [upcaster failed](#upcasting) on it. |

The exception has the stored `EventName` and `SchemaVersion`, and its message contains no payload. **Its inner
exception can:** a `JsonException` can quote what a converter reports, so decide what you log. Any other exception of
a converter passes unchanged. No event is skipped.

## Upcasting

When the shape of an event changes, register its type under the new version and give the codec a step from each old
one. Stored events don't change:

```csharp
// Version 1 called the member "quantity".
sealed class ReceivedV1ToV2() : JsonEventUpcaster("inventory.stock.received", 1, 2)
{
    public override JsonElement Upcast(JsonElement payload)
    {
        JsonObject json = JsonNode.Parse(payload.GetRawText())!.AsObject();
        json["receivedQuantity"] = payload.GetProperty("quantity").GetDecimal();
        json.Remove("quantity");
        return JsonSerializer.SerializeToElement(json);
    }
}
```

- **An added optional member usually needs no new version.** `string? DeliveryReference = null` reads as null when the
  stored JSON has no such member. If your convention wants a new version all the same,
  `JsonEventUpcaster.PassThrough(name, 1, 2)` passes the payload on unchanged; it adds no member and skips no check of
  a required one.
- **A step keeps the name and raises the version,** by one or more. Steps run one after another until a registered
  version. The constructor throws `ArgumentException` for two steps from the same version, a step from a version that
  a type has, and steps that end at no registered version.
- **A step is pure and safe for concurrent use,** and returns JSON that is still readable, such as the result of
  `SerializeToElement`. A disposed document throws `ObjectDisposedException`.
- **A stored payload that a step can't read** throws `EventDecodingException` with `InvalidPayload` and the stored
  name and version. That covers undefined or null input and output, `JsonException`, and the `KeyNotFoundException`,
  `InvalidOperationException` and `FormatException` that methods such as `GetProperty` and `GetInt32` throw. Another
  exception of your step passes unchanged.
- **`Serialize` runs no step.** It writes the registered version.

**Deploy readers of a new version before its writers:** an older codec throws `UnknownEvent` for it. A new shape alone
needs no rebuild of stored state. When the meaning of the state changes,
[change its definition number](../../Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#changing-the-inline-state-or-evolve).

The Wholesale sample has a
[codec](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionCodec.cs) with an upcaster,
and
[tests that read and rebuild mixed versions](../../../samples/Wholesale/Tests/EventPersistence/StockUpcastingTests.cs).

## Not supported

- Finding event types by scanning, source generation of registrations, other formats and AOT.
- Changing stored events, reading a new version with an old type, renaming an event, and splitting or merging events.
- Storing, sending and retrying.
