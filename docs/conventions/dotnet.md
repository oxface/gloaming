# .NET conventions

These rules apply to the C# in this repository; a rule about public types covers the shipping
packages. Cite a rule by its name. **Check** says what enforces it: a named build diagnostic or
test, or review. An exception that a rule names is no precedent for another one.

Rules for packages, dependencies, registration, SQL and transactions are in the
[library design conventions](library-design.md). Rules for tests are in the
[test strategy](../../tests/STRATEGY.md), which says which test goes where, and the
[test guide](../../tests/README.md#test-rules), which says how to write it.

## Layout

### Statement spacing

Blank lines show where one step ends and the next begins.

Use a blank line after initial argument/exception guards, before the main operation. Separate a
completed block from the next independent statement with a blank line, including after loops,
`using` blocks and local functions. Keep connected clauses (`else`, `catch`, `finally`) together; do
not add a blank line before the enclosing block's closing brace or a connected delimiter. Use the
same separation after an unbraced guard that throws or returns.

CSharpier keeps these blank lines but does not add them;
`dotnet format style Gloaming.slnx --diagnostics IDE2003 --severity warn` adds the one after a
block. **Check:** IDE2003, a build failure, for a statement that follows a block or `switch` at
once; `csharpier check` for no blank line before a closing brace or a connected clause; review for
the rest, such as a guard without braces or a comment line after the block. Apply what only review
holds to code you edit, not to the whole repository.

### One type per file

A file holds one top-level type and has its name, so a type can be found by its file. An
implementation class is not nested in a static extension class. The one file with several types is
the `Behaviour.cs` of a test suite, which holds the classes that only derive the
[shared test bodies](../../tests/STRATEGY.md#shared-test-bodies). A file name differs from its
type's in only three other forms: `<Type>.<Part>.cs` for a part file, the name that EF generates for
a migration, and, for a generic type that shares its name with another type in the folder, its type
parameters in braces, as in `IEventSink{TModule}.cs`. **Check:** review.

### Private fields

Private instance fields are `_camelCase`, so a field is never mistaken for a parameter. Constants
and static readonly fields are `PascalCase`. **Check:** IDE1006, a build failure.

### Constructors

In library code, use a primary constructor for a record, and for a type that only stores its
parameters. Any other type has an explicit constructor that assigns readonly fields, because a
primary constructor's parameters are mutable and cannot carry the field prefix. A record that is a
key or an ID, such as `DueIntentKey` or `TenantId`, also has an explicit constructor, which refuses
an invalid value, and its properties have no `init`, so that neither `new` nor `with` makes an
invalid one. **Check:** review.

## Types and members

### Sealed types

A concrete public class is `sealed`; a public base meant for derivation is `abstract`. A class
then becomes an extension point only on purpose. **Check:** review.

### Enum values

Assign every enum member an explicit numeric value, starting at 1. Reserve 0 for invalid
or uninitialized data; it must not represent a valid domain state, including anonymity.
Keep assigned numbers stable when adding or reordering members. Changing persisted numbers
requires an explicit data migration.

Explicit numbering does not prevent a cast or deserializer from producing 0 or another
undefined value. Validate enum values at external-input and persistence boundaries before
accepting them as valid application state. **Check:** review.

### Stored JSON names

The property names of a JSON document that Gloaming defines and stores are part of the stored
format. A test fixes those names independently of the code that writes the document, so a rename
that changes the stored format fails the test. **Check:** review when a stored format or its writer
changes.

### Options

A type that a caller passes and whose members are all optional is an options type, whatever its
name: `DeadLetterQuery` is one, and `FeedLimits`, which requires both of its limits, is not. An
options type is a `sealed record` without positional parameters. Its settings are `init` members
with defaults, validated where the type is accepted. Adding a setting then changes no constructor
and is not a breaking change. A type that the host binds through `IOptions<T>` is a class with `set`
members instead. A single setting is a parameter, not an options type. **Check:**
[`PublicRecordTests`](../../tests/Architecture.Tests/PublicRecordTests.cs) for the shape of public
`*Options` types that a caller passes; `HttpTenantContextOptions` is the one that the host binds.
Review the rest.

### Collections

A list or set that a caller reads from a Gloaming type, as a property or a returned value, is never
null, is empty when there is nothing in it and is typed `IReadOnlyList<T>` or `IReadOnlySet<T>`, so
the caller needs no null check. A member that a consumer implements for Gloaming to read, and that
no public Gloaming type implements, is outside this rule. So is a parameter: an optional collection
parameter can be null, which means the same as empty. A member that implements a framework's
interface has the type that the interface declares: `EfCheckpointStore.RetrieveIndexAsync` returns
a `ValueTask<IEnumerable<CheckpointInfo>>`, as the framework's `ICheckpointStore<JsonElement>` does.
Where the interface allows it, that collection too is never null, and is empty when there is nothing
in it. A dictionary in the public API is a non-null `IReadOnlyDictionary<TKey, TValue>`. **Check:**
review.

`OutboxDispatchOptions.RouteKeys` is an exception. It is an `IReadOnlyCollection<string>?`, where
null selects every route and an empty list is refused: a list that came out empty by mistake must
not claim every route.

### Payload in records

A public record that carries a payload, envelope or consumer state overrides `ToString` to print
identifying members only, because the generated one writes every member to a log. **Check:**
`PublicRecordTests` for a record class with a member named `Payload`, `Envelope`, `State` or
`Event`; review for a record struct and for cargo under another name.

### Limits

Name a limit `Max*`. For a fixed limit use a constant where its type allows one and a static
readonly field otherwise. One word for one concept lets a reader find every limit. **Check:** review
names in the public API diff and look for unnamed limits in the implementation.

### Context type parameter

The type parameter for a consumer's `DbContext` is `TContext` in every package. **Check:** review
of the public API file's diff.

## Asynchronous code, time and locks

### Cancellation

`CancellationToken` is the last parameter. It is optional on a method that a consumer calls, also
when a consumer can implement it, as with the members of `IEventStore<TAggregate>`,
`IAggregateRebuilder<TAggregate>` and `IEventHistoryReader`. It is required on a member that a
consumer implements and only Gloaming calls, so an implementer cannot overlook it. **Check:** CA1068
for the position; review for the rest.

### Task by default

Return `Task`. Return `ValueTask` only where a framework interface has it or the member usually
completes synchronously, because a `ValueTask` may be awaited only once. **Check:** review.

### ConfigureAwait

Don't use `ConfigureAwait` to leave the synchronization context: the libraries target ASP.NET Core
and generic-host applications, which have none. Its one use is
`ConfigureAwaitOptions.SuppressThrowing`, to wait for a task without throwing its exception.
**Check:** review; CA2007 stays off.

### Time

Library code takes the current time, delays and timeouts from `TimeProvider`, so a test can
control them. `Stopwatch` is fine for elapsed time. SQL that needs the current time takes it from
the database ([Raw SQL](library-design.md#raw-sql)). **Check:** RS0030 for the calls listed in
[`BannedSymbols.txt`](../../src/BannedSymbols.txt); review for the rest.

### Locks

A lock is a `System.Threading.Lock`, not an `object`: the type states the purpose, and the
compiler warns when it is converted to another type. **Check:** IDE0330, a build failure.

## Public API

### Public API files

Each shipping package lists its public API in the `PublicAPI.Unshipped.txt` beside its project
file. [PublicApiAnalyzers](https://github.com/dotnet/roslyn/blob/main/src/RoslynAnalyzers/PublicApiAnalyzers/PublicApiAnalyzers.Help.md)
fails the build when a public or protected symbol is missing from the file (RS0016) or a listed
entry no longer exists (RS0017). Update the file in the same commit as the API: add entries
with `dotnet format analyzers <project> --diagnostics RS0016`, or the IDE's code fix, and delete
the entries of removed or changed symbols. Signatures carry nullability (`string!`, `string?`).
The file's diff is the public API diff that a pull request presents for review.

Until 1.0 every entry stays in the unshipped file, and all packages share the empty
[`src/PublicAPI.Shipped.txt`](../../src/PublicAPI.Shipped.txt) that the analyzer requires. RS0026
and RS0027, which protect a shipped API when optional parameters are added, are off until then.
At 1.0 each package moves its entries into its own shipped file and the two rules are turned on.
**Check:** RS0016 and RS0017.

### Glossary names

A public name uses the [glossary](../../CONTEXT.md) term for its concept, or the word of the
family's README where the glossary has none, so one concept has one word. A new concept gets its
glossary entry in the same pull request. **Check:** review.

### Method verbs

The verb of an extension method tells the reader what it extends:

- `Add*` extends `IServiceCollection`.
- `Use*` extends `DbContextOptionsBuilder` or `IApplicationBuilder`.
- `Has*` and `With*` extend EF model builders, with the meaning EF gives them.
- `Configure*` extends `ModelBuilder` and maps one Gloaming table, or the tables that one DDL
  function creates together.
- `Require*` and `Allow*` extend `IEndpointConventionBuilder`, as ASP.NET Core's
  `RequireAuthorization` and `AllowAnonymous` do.

Each returns the receiver it extends, never `void`, so calls can be chained.

A method that returns SQL text for the consumer to run is named `Create…Sql`, as in
`CreateOutboxTableSql`, because without the suffix the call reads as one that runs the SQL.
**Check:** review of the public API file's diff.

These methods are exceptions:

- `ConfigureEventReactions` maps no table, and `ConfigureEventSourcingStorage` maps two.
- `ConfigureAudit`, `ConfigureAgentHistory`, `ConfigureAgentCheckpoints` and
  `ConfigureConversationTranscript` return the table's `EntityTypeBuilder`.
- `HasSaveCapability` also extends `IMutableModel`.
- `UseTenantSubdomainHosts` extends `HostFilteringOptions`.
- On `TenantContext`, `RequireTenant` returns the tenant ID. On `ActorContext`,
  `RequireIdentifiedActor` returns the identified actor.
- `TenantRls.GenerateApplyScript` is named for `ApplyAsync`, which runs the script that it returns.

### Decided names

These names are settled, so that one concept is not named twice. Use them in new code and text.

| Concept | Name |
| --- | --- |
| Row-level security in PostgreSQL | The stem `Rls`, as in `AddPostgresTenantRls` and `TenantRlsTable` |
| Protecting an entity's table with it | `HasRls`, `HasRlsPolicy` |
| Registering a save guard | `Add*SaveGuard`, as in `AddAuditSaveGuard` |
| Installing the save coordinator on a context | `UseGloamingSaveCoordinator` |
| Declaring in the model that a save capability is required | `HasSaveCapability` |
| Asking a model whether a save capability is required | `IsSaveCapabilityRequired` |
| Registering a save capability | `AddSaveCapability` |
| The phase in which a save capability runs | `SaveCapabilityPhase` |
| Making a dead letter eligible again | `RedriveAsync`, `DeadLetterRedriveResult` |

[Limits](#limits) and the [context type parameter](#context-type-parameter) have their own rules.
**Check:** review of the public API file's diff.

### Extension classes

An extension class is named for its feature and for what it extends, as in .NET itself:
`<Feature>ServiceCollectionExtensions`, `<Feature>ModelBuilderExtensions`. It extends one receiver
type. **Check:** review of the public API file's diff.

`SaveCapabilityModelExtensions` is an exception: it extends `IMutableModel` and `IReadOnlyModel`, which
are one hierarchy. `ActorContextRequirements` and `TenantContextRequirements` are named for what their
methods require of the context.

### XML documentation

IntelliSense shows the summary first, so `<summary>` is one sentence that says what the member
does. Limits, ordering and caveats go in `<remarks>`. Every parameter has a `<param>` tag, every
type parameter a `<typeparam>` tag and every returned value a `<returns>` tag. Every exception that
a caller can act on has an `<exception>` tag. Don't mention pull requests, issues or reviews.
**Check:** CS1591 for a missing comment;
[`PublicDocumentationTests`](../../tests/Architecture.Tests/PublicDocumentationTests.cs)
for a missing `<param>`, `<typeparam>` or `<returns>`, a comment without a `<summary>` or
`<inheritdoc/>`, and `<para>` in a summary; review for the rest, the one sentence and the
`<exception>` tags included.

### Positional parameters

Give every positional parameter of a public record a `<param>` tag on the record. The compiler
reports a missing tag only when another parameter of the same record has one. Document the
primary-constructor parameters of a public class the same way. **Check:**
[`PublicDocumentationTests`](../../tests/Architecture.Tests/PublicDocumentationTests.cs).

### Delegates

A named interface has a place to document what its implementer must do; `Func` and `Action` have
only a signature. A public or protected signature contains a delegate only as:

1. a configure callback `Action<TOptions>` or `Action<TBuilder>` in a parameter named
   `configure…`;
2. an `Expression<Func<…>>` member selector;
3. a delegate the host framework mandates, such as ASP.NET Core's `RequestDelegate`, or a
   member that overrides or implements a framework member;
4. a pure selector of at most one argument that Gloaming calls synchronously and that a
   consumer would not register in DI or test alone.

Everything else is a named interface: anything asynchronous, anything with a synchronous and
an asynchronous pair, anything that begins, commits or holds a resource, and anything that
receives `IServiceProvider`. Don't add a `Func<IServiceProvider, T>` factory overload: a
consumer who constructs a service explicitly registers it with native DI. Declare no custom
delegate type. **Check:** [`PublicApiShapeTests`](../../tests/Architecture.Tests/PublicApiShapeTests.cs).
Of kind 4 the test checks the signature: a parameter, or a property with a setter; a `Func` of at
most one argument; nothing awaitable, no asynchronous sequence and no `IServiceProvider` in it; no
disposable result. Review checks the rest: that the consumer supplies the delegate and Gloaming
calls it, synchronously; that it is pure; that no type in it hides an asynchronous operation, a
resource or the service provider; and that a consumer would not register it in DI or test it alone.

### Tuples

No tuple in a public signature. A record names the shape and its parts. **Check:**
`PublicApiShapeTests`.

### Attributes

No custom attribute for discovery or registration; register explicitly, so the consumer's code
shows what runs. An attribute is allowed where the host framework's metadata model is
attribute-shaped, such as ASP.NET Core endpoint metadata. **Check:** `PublicApiShapeTests` for the
package and the targets of an attribute; review that it is read only from the endpoint's metadata.

## Exceptions

### Exception types

Throw the BCL type that fits, so that the same failure has the same type in every package:

| Situation | Type |
| --- | --- |
| An argument is wrong | `ArgumentException` or a type derived from it |
| The state is wrong, a row that the operation requires does not exist, or a setting is missing | `InvalidOperationException` |
| A JSON value that is being admitted breaks the admission rule or its limit, also when it is an argument | `JsonException`, thrown by `Gloaming.Json` |
| A stored value can no longer be read, or a received value, such as a reply or a delivery, is not valid, JSON included | `InvalidDataException`, or the type declared for it, such as `MessageEnvelopeException` |
| The caller cancelled, or a time limit passed | `OperationCanceledException`, `TimeoutException` |

A driver, or EF around it, can report a statement that the caller cancelled as another exception. An
operation then throws `OperationCanceledException` with the caller's token instead, and with that
exception as the inner one. Pass an EF call through
[`CallerCancellation`](../../src/Gloaming.EntityFrameworkCore/README.md#the-callers-cancellation-for-capability-authors),
whose guide has the limits. Around consumer code, such as a handler, only an exception with a
`DbException` in its chain counts, so that the code's own failure stays what it is
([inbox recovery](../../src/Gloaming.Messaging/docs/inbox-recovery.md#what-commits-after-a-failure)).
`Gloaming.CommandReceipts.Sqlite`, `Gloaming.EventSourcing.Sqlite` and most operations of
`Gloaming.Messaging.Sqlite` are exceptions: they let the driver's exception through when a wait for a
lock times out after the cancellation
([command receipts](../../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.Sqlite/README.md#the-write-lock-serializes-attempts),
[SQLite limits](../../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#limits)).

Another situation takes the most specific BCL type that fits, such as `DBConcurrencyException` for a
locked row that changed. A member that implements a framework's interface throws what the framework
documents.

Declare an exception type only when a caller catches it to act differently or reads its properties.
Give a size limit its own type only where the caller never passed the value, as with an agent
history snapshot or a feed event. The type:

1. is `sealed`, and its constructors are ordinary public constructors that take exactly what the
   library passes, so a consumer's test can construct it;
2. derives from the BCL type it refines: `InvalidOperationException` for a conflict with current
   state, or for a state the operation requires and lacks. It derives from `Exception` when no
   BCL type fits or the fitting one is sealed, as `InvalidDataException` is: input or stored data
   that is not valid, a wrapped failure of delegated work, or an outcome that was not confirmed;
3. never derives from `AggregateException`: `Flatten` returns, and `Handle` throws for what its
   predicate leaves unhandled, a plain `AggregateException` without the type's own properties.
   Pass the original failure as the inner exception, expose a second one as a property and
   include it in `ToString`, so a log keeps both;
4. exposes identifying properties, never payload, and names the property that holds its reason
   enum `Reason`.

**Check:** [`PublicExceptionTests`](../../tests/Architecture.Tests/PublicExceptionTests.cs) for
the base, sealing, public constructors and the name `Reason`; it lists every public exception
with its base, so update the list with the type. Review for the rest: whether the type is needed,
what its constructors take, that both failures are kept, and that no payload is exposed.

The operations that own their transaction state how they report failure in their own guides, for
example [aggregate regeneration](../../src/Gloaming.EventSourcing/docs/maintenance.md#regenerate-one-stream)
and the [projection runner](../../src/Gloaming.EventSourcing/docs/maintenance.md#run-a-projection).

### Exception reasons

Where a caller acts differently on a condition, the existing typed exception carries a reason
enum in its `Reason` property, not a string. The message is for people: neither a caller nor a
[test](../../tests/README.md#assert-the-type-and-the-state) reads it to tell conditions apart.
A name that the message gives its reader, such as the service registered twice, is part of the
contract. The sentence around it is not. **Check:** review.

### Expected outcomes

An outcome that the caller must expect, such as no work, a lost claim or a recorded failure, is a
returned value. A broken assumption is an exception. **Check:** review.

### Quoted data

An error from parsing stored or received data can quote a fragment of it. When an exception carries
such an error as its inner exception, say so in its documentation. In library code, log the identity
and the exception type instead of such an error, also when another exception carries it. An
exception that consumer code throws is the consumer's, and is logged whole. **Check:** review.

### Catching

Catch `Exception` only around consumer code, for cleanup, to record the failure on an activity and
rethrow it, to wrap a failure whose outcome the caller must know is uncertain, or at the top of a
worker. Let the caller's cancellation through, unless the operation's documented result reports it.
**Check:** review.

### Log or throw

Log a failure or throw it, not both, so that one failure is one log entry. A worker is the place that
logs what was thrown. Another operation logs a failure only when it returns an outcome instead of
throwing. **Check:** review.

## Telemetry

### Telemetry names

A name is a contract once a dashboard uses it. Metrics and spans are named
`gloaming.<family>.<noun>`. An attribute uses the OpenTelemetry semantic-convention key where one
exists and a `gloaming.` key otherwise. Every metric has a description and a unit in
[UCUM](https://ucum.org/ucum) notation, such as `s` for seconds. A duration metric states its
histogram buckets. The activity source and meter carry the package version without the commit
suffix, because the assembly version stays `1.0.0.0` in every release. **Check:** review.
