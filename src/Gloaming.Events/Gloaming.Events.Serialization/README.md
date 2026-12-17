# Explicit JSON event serialization

A package-free .NET 11 codec for explicitly registered durable event identities and native
JSON payloads. Adopt it without EF, HTTP, DI, actor identity, tenancy, messaging or the sample
module layout. `Events` is a naming family; there is no umbrella package or shared event base.

## Consumer usage

Define your own family interface and concrete reference event types, then construct one codec
with native `JsonSerializerOptions` and explicit registrations:

```csharp
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
};
var codec = new JsonEventCodec<IStockPositionEvent>(options,
[
    EventRegistration<IStockPositionEvent>.For<StockPositionOpened>(
        "inventory.stock-position.opened", 1),
    EventRegistration<IStockPositionEvent>.For<StockPositionReceived>(
        "inventory.stock-position.received", 1),
]);

SerializedEvent stored = codec.Serialize(received);
IStockPositionEvent decoded = codec.Deserialize(
    stored.EventName, stored.SchemaVersion, stored.Payload);
```

See the complete Inventory [registration](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionCodec.cs).

## Guarantees and errors

Construction copies registrations into private dictionaries and clones/freezes native JSON
options. Each concrete event type has one write identity per codec; each exact name/version
pair has one type. Conflicts fail with `ArgumentException` instead of depending on order.
Names must be nonblank and versions positive. Accepted names are preserved and compared
ordinally, without normalization. Abstract/interface registrations are rejected.

Serialization dispatches the exact runtime type, including when the value is passed through
its family interface. An unregistered type raises `InvalidOperationException`; no base-type
fallback, CLR-derived alias or additional payload discriminator is supplied. Serialized output
contains its registered name/version and native `JsonElement`. `SerializedEvent` is an ordinary
data record, not a validator for envelopes manually constructed by a consumer.

Deserialization selects an exact registered pair or an explicitly configured upcasting path.
Unknown names and unsupported versions
raise `EventDecodingException` with `UnknownEvent = 1`; null results, undefined payloads and
native `JsonException` failures use `InvalidPayload = 2`. The requested name/version are
available on the exception. The outer message does not include the payload; native inner
JSON exceptions are retained and can carry converter diagnostics. Consumers choose logging
and attach stream/event position or product error context. No event is skipped or implicitly upgraded.

Other converter/configuration exceptions retain their native type. Null arguments are caller
errors. The caller parses source JSON and supplies a live element during decoding; malformed
JSON text, disposed source documents and envelope-field extraction remain caller concerns.
Serialization returns a payload without a caller-owned temporary document to keep alive.

## Consumer choices and limits

Required fields, optional defaults, converters, enum representation, naming and unmapped-field
policy belong to your native options/event contract. The codec does not force the sample's
JSON policy or validate business rules. See native
[required fields/constructor parameters](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/required-properties)
and [nullable annotations and their limits](https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/nullable-annotations).
Both sample families deliberately enforce their required fields in different native ways.

Changing the original options or registration collection cannot rebind an established codec.
Native converter/resolver objects are shared by reference, not deep-cloned; their mutable
state, thread safety and lifetime remain your responsibility. With concurrently usable
converters/resolvers, an established codec supports concurrent calls without rebinding its
registry/options.

Use ordinary construction or your chosen DI lifetime. There is no disposal, operation scope or
I/O inside the codec.

The typed registration factory has one local CA1000 suppression: the family type belongs
on the registration and its method selects the concrete event type. No global analyzer disable
or extra factory facade is required.

## Explicit historical schema upgrades

Register the current CLR event's write schema once, then supply consumer-owned upcasters as
the optional third constructor argument:

```csharp
var codec = new JsonEventCodec<IStockPositionEvent>(options,
[
    EventRegistration<IStockPositionEvent>.For<StockPositionReceived>(
        "inventory.stock-position.received", 2),
],
[
    new ReceiptV1ToV2(),
]);
```

Derive from `JsonEventUpcaster`, passing the durable name and source/target schema versions
to its protected constructor, and override `JsonElement Upcast(JsonElement payload)`.
The Inventory [receipt transformation](../../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/ReceiptV1ToV2.cs)
renames `quantity` to `receivedQuantity` without changing domain facts. The
[upcasting tests](../tests/EventsSerialization.Tests/UpcastingTests.cs) chain steps through
intermediate versions and jump versions explicitly. These transformations belong
to their consumers; the codec owns route selection, ordered execution and terminal CLR dispatch.

An additive optional field usually needs no transformation or version bump:
`string? DeliveryReference = null` supplies null when absent under the sample's native options.
Nullable alone need not make a constructor argument optional. If your schema convention requires
a bump, register the current type at v2 and supply
`JsonEventUpcaster.PassThrough("inventory.stock-position.received", 1, 2)`.
This declares compatible JSON; it neither inserts fields nor bypasses required-field validation.

Every step keeps its exact ordinal event name and increases its schema version. Explicit
jumps are allowed. Duplicate sources, a source also registered as an exact CLR schema, and
paths without an exact terminal registration fail construction with `ArgumentException`.
Declared intermediate sources can be decoded directly. There is no nearest-version fallback,
assembly discovery or order-dependent branching. Distinct CLR types may hold exact
registrations under one name at different versions; a single CLR type has one write registration.

For an upgrade, the codec clones the live source and each live intermediate element. Upcasters
must return defined, nonnull JSON and keep their result alive until the codec receives it;
returning an already disposed document is a programmer error. `SerializeToElement` is a simple
way to return owned JSON. Cloning owns document lifetime, not EF tracking or JSON mutation.
Transforms must be pure and safe for concurrent use; the codec does not enforce consumer
determinism, converter/transform thread safety or domain semantics.

Undefined/null upgrade input or output and native `JsonException` from a step or terminal
decode use `InvalidPayload`. So do `KeyNotFoundException`, `InvalidOperationException`
and `FormatException` from a step, which `JsonElement` accessors such as `GetProperty`,
`GetInt32` and `GetGuid` throw for a stored payload of the wrong shape; the original is the inner
exception. Unknown/future/undeclared identities use `UnknownEvent`
before payload inspection. Failures retain the original requested stored name/version.
Other consumer failures and disposed elements (`ObjectDisposedException`) propagate natively.
Serialization never invokes
upcasters: the registered runtime type determines the current write identity.

## Durable message payload adoption

The [Rendering consumer](../../Gloaming.Messaging/samples/Delivery/Rendering/RenderExportHandler.cs) also uses this
codec for explicit exports.render message schemas. Its receiver-local v1-to-v2 transformation
renames Pages to PageCount without changing the retained message. A concrete command record can
serve as TEvent; no event base, marker interface or event-store dependency is required.

Only the receiving sample references Serialization. Messaging libraries and the native-JSON
producer do not. Intake retains the original schema/payload for duplicate comparison; the
handler decodes again during processing. EventDecodingException is translated into the
consumer's admission/failure-policy boundary. Codec registrations do not grant operator authority
or perform message retry. See the
[Messaging contract](../../Gloaming.Messaging/docs/schema-compatibility.md) for the selected
PostgreSQL/HTTP/RabbitMQ and deployment/rollback boundaries.

## Event-store composition

Wholesale uses this codec for event-store envelope encoding and explicit historical decoding.
It maps each exact durable name/schema pair back to the concrete registered CLR fact shape; its
[PostgreSQL replay tests](../../../samples/Wholesale/IntegrationTests/EventPersistence/AppendTests.Upcasting.cs)
read and rebuild mixed-schema history without rewriting stored facts. The provided event store
does not depend on this package: direct JSON or other explicit encoders remain possible.

Upcasting changes read-time interpretation only. Stored JSONB, event IDs, positions and times
remain untouched. Compatible readers must be deployed before newer-schema writers; older codecs
cannot read those writes. A shape-only upgrade need not rebuild already correct inline state.
Projection-meaning changes need consumer-controlled rollout and maintenance. EventSourcing's
explicit regeneration and its separately selected
[PostgreSQL feed](../../Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore.Postgres/README.md)
own persisted maintenance and secondary projections, independently of this codec.

## Not supported

- Generated or assembly-scanning registration, registration middleware, other serialization
  engines and AOT.
- Domain-event collection, a bus or handler registry, dispatch, persistence, transactions, retry
  and stream metadata.
- Reverse conversion, alias rename, event split/merge, stored-row migration, automatic acceptance
  of historical schemas and orchestration of schema migrations or projection rebuilds.
- Zero-downtime schema rollout is not certified, and transport or deployment topologies beyond
  the demonstrated consumers are unproven.
