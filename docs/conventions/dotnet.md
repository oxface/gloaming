# .NET conventions

These rules apply to the C# in this repository; a rule about public types covers the shipping
packages. Cite a rule by its name. **Check** says what enforces it: a named build diagnostic or
test, or review. This page records no exception to a rule: code that breaks a rule is a
defect, and either the code is repaired or the rule is corrected.

Rules for packages, dependencies, registration, SQL and transactions are in the
[library design conventions](library-design.md). Rules for tests are in the
[test strategy](../../tests/STRATEGY.md), which says which test goes where, and the
[test guide](../../tests/README.md#test-rules), which says how to write it.

## Layout

### Statement spacing

Blank lines show where one step ends and the next begins.

Use a blank line after a method's guards, before the main operation, and after a later guard. A
guard is a statement whose only effect is to stop the method, a loop or its current round for an
invalid argument or state, and whose result is not used. A cancellation check is a guard, also in
the middle of a method. What a test checks of its subject, with `Assert`, `EnsureSuccessStatusCode`
or a call that throws when the check fails, is not one. Any other `if` without braces that throws,
returns or leaves a loop or its current round is separated in the same way. Guards and such `if`s
that follow each other may stand together, with the blank line after the last one.

Separate a statement that ends with the closing brace of its block, such as a loop, a `using`
statement, a `try` or a local function, with a blank line from the next independent statement, or
from the comment line above that statement. A loop or a `using` statement without braces is one
statement, and needs no blank line after it for that reason alone. Keep connected clauses (`else`,
`catch`, `finally`) together; do not add a blank line before the enclosing block's closing brace or
a connected delimiter.

CSharpier keeps these blank lines but does not add them;
`dotnet format style Gloaming.slnx --diagnostics IDE2003 --severity warn` adds the one after a
block. **Check:** IDE2003, a build failure, for a statement that follows a block or `switch` at
once; `csharpier check` for no blank line before a closing brace or a connected clause; review for
the rest, such as a guard without braces or a comment line after the block.

### Using lines

A C# file has no `using` line that nothing uses. In a project of the solution, `dotnet format style
Gloaming.slnx --diagnostics IDE0005 --severity warn` removes them. **Check:** IDE0005, a build
failure.

### One type per file

A file has the name of its one top-level type, so a type can be found by its file. A part file is
`<Type>.<Part>.cs`, a migration has the name that EF generates, and a generic type that shares its
name with another type in the folder has its type parameters in braces, as in
`IEventSink{TModule}.cs`. The `Behaviour.cs` of a test suite is named for its content: it holds the
classes that only derive the [shared test bodies](../../tests/STRATEGY.md#shared-test-bodies). An
implementation class is not nested in a static extension class. **Check:** review.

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
`*Options` types that a caller passes; review for those that the host binds and for the rest.

### Collections

A list or set that a caller reads from a public Gloaming type, as a property or a returned value, is
never null, is empty when there is nothing in it and is typed `IReadOnlyList<T>` or
`IReadOnlySet<T>`, so the caller needs no null check. The rule covers what Gloaming implements, not
a member that only consumers implement for Gloaming to read. An optional collection parameter can be
null, which means the same as empty. A member that implements a framework's interface has the type
that the interface declares: `EfCheckpointStore.RetrieveIndexAsync` returns a
`ValueTask<IEnumerable<CheckpointInfo>>`, as the framework's `ICheckpointStore<JsonElement>` does.
Where the interface allows it, that collection too is never null, and is empty when there is nothing
in it. A dictionary in the public API is a non-null `IReadOnlyDictionary<TKey, TValue>`. **Check:**
review.

### Payload in records

A public record with a payload, an envelope, consumer state or an exception among its members
overrides `ToString` to print what identifies it and none of that content, and of an exception at
most the type name, because the generated one writes every member to a log. **Check:**
`PublicRecordTests` for a record class with a member named `Payload`, `Envelope`, `State` or
`Event`; review for a record struct, for an exception and for cargo under another name.

### Limits

Name a limit `Max*`. For a fixed limit use a constant where its type allows one and a static
readonly field otherwise. One word for one concept lets a reader find every limit. **Check:** review
names in the public API diff and look for unnamed limits in the implementation.

### Context type parameter

The type parameter for a consumer's `DbContext` is `TContext` in every package. **Check:** review
of the public API file's diff.

## Asynchronous code, time and locks

### Cancellation

`CancellationToken` is the last parameter. It is required on a member that a consumer or another
Gloaming package implements and only Gloaming calls, and on each implementation, so that an
implementer cannot overlook it. It is also required on a method that exists to translate the
cancellation of that token, as those of `DriverCallCancellation` do, where a default would leave
nothing to translate. On every other public method it is optional, also when a consumer can
implement it, as with the members of `IEventStore<TAggregate>`, `IAggregateRebuilder<TAggregate>`
and `IEventHistoryReader`. **Check:** CA1068 for the position; review for the rest.

### Task by default

Return `Task`. A `ValueTask` may be awaited only once, so return it only where a framework type
declares it, where the member hands on a call that returns one, or on a member that a consumer
implements and that can have its answer without waiting, such as a tenant resolver.
**Check:** review.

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
- `Use*` extends `DbContextOptionsBuilder`, `IApplicationBuilder` or a framework's options object,
  such as `HostFilteringOptions`, which it changes.
- `Has*` and `With*` extend EF model builders, with the meaning EF gives them.
- `Set*` extends EF's mutable metadata, such as `IMutableModel`, as EF's own `Set*` methods do.
- `Configure*` extends `ModelBuilder` and maps one Gloaming table, or related tables that one DDL
  function creates together or that the method validates together.
- `Require*` and `Allow*` extend `IEndpointConventionBuilder`, as ASP.NET Core's
  `RequireAuthorization` and `AllowAnonymous` do.
- `For*` extends `IServiceScopeFactory` and returns a factory for one context, as `ForTenantContext`
  does for one `TenantContext`.

Each of these returns the receiver it extends, never `void`, so calls can be chained, with two
exceptions. A `For*` method returns a new factory and leaves its receiver unchanged. A `Configure*`
method that maps one public entity type returns that type's builder, so that the consumer can
configure it further, as `ConfigureAudit` does.

A method that returns SQL text for the consumer to run is named `Create…Sql`, as in
`CreateOutboxTableSql`, because without the suffix the call reads as one that runs the SQL.
**Check:** review of the public API file's diff.

### Decided names

These names are settled, so that one concept is not named twice. Use them in new code and text.

| Concept | Name |
| --- | --- |
| Row-level security in PostgreSQL | The stem `Rls`, as in `AddPostgresTenantRls` and `TenantRlsTable` |
| Protecting an entity's table with it | `HasRls`, `HasRlsPolicy` |
| Registering a save guard | `Add*SaveGuard`, as in `AddAuditSaveGuard` |
| Installing the save coordinator on a context | `UseGloamingSaveCoordinator` |
| Declaring in the model that a save capability is required | `HasSaveCapability` on `ModelBuilder`, `SetSaveCapability` on `IMutableModel` |
| Asking a model whether a save capability is required | `IsSaveCapabilityRequired` |
| Registering a save capability | `AddSaveCapability` |
| Verifying that a context runs the save capabilities that its model declares | `VerifySaveCapabilities` |
| The phase in which a save capability runs | `SaveCapabilityPhase` |
| Making a dead letter eligible again | `RedriveAsync`, `DeadLetterRedriveResult` |

[Limits](#limits) and the [context type parameter](#context-type-parameter) have their own rules.
**Check:** review of the public API file's diff.

### Extension classes

An extension class is named for its feature and for what it extends, as in .NET itself:
`<Feature>ServiceCollectionExtensions`, `<Feature>ModelBuilderExtensions`. It extends one receiver
type, or the types of one hierarchy, as `SaveCapabilityModelExtensions` does for EF's model
interfaces. **Check:** review of the public API file's diff.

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
4. a pure selector of at most one argument, or a factory without arguments that only makes a fresh
   value for each call, that Gloaming calls synchronously and that a consumer would not register in
   DI or test alone.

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

After the caller cancelled, an exception that gets out of an operation is an
`OperationCanceledException` with the caller's token, and with the original as the inner one, in
three cases:

1. A call that Gloaming makes itself to a driver, a broker client or EF ended with another exception
   because of the cancellation.
2. An operation that does database work ended with a cancellation of another token, or with a
   failure that has a `DbException` in its chain. This includes consumer code that it runs as part
   of that work, such as a handler, a publisher, a reducer or a save capability.
3. Gloaming passed on a token that it made itself, linked or timed, and the failure names that
   token.

A call that only passes the caller's own token to the caller's own code, and does no database work,
lets that code's exception out as it is. A step that no longer takes the caller's token, such as a
commit or the recording of an outcome, is not cancelled: its failure keeps its type. An operation
that returns a result, such as a report, reports that result. The translation can't tell why a call
failed, so the package's guide tells the caller to read the inner exception before retrying and says
what can already have happened.

Pass an EF call through
[`CallerCancellation`](../../src/Gloaming.EntityFrameworkCore/README.md#the-callers-cancellation-for-capability-authors),
whose guide has the limits. Pass one driver call through `DriverCallCancellation` where the driver
can end it with another exception because of the cancellation, and consumer code inside database
work through `DatabaseCancellation`. The second translates only a cancellation of another token and
an exception with a `DbException` in its chain, so that the code's own failure stays what it is
([inbox recovery](../../src/Gloaming.Messaging/docs/inbox-recovery.md#what-commits-after-a-failure)).
It serves a driver call too where the driver reports a cancellation in no way but these two, as
Microsoft.Data.Sqlite does. Both are in
[`Gloaming.AdoNet`](../../src/Gloaming.AdoNet/README.md#the-callers-cancellation).

Start the work for `AwaitAndTranslateAsync` of these two in an async method that no override can
replace, because what a call throws before it returns its task escapes the translation. **Check:**
[`TranslatedCallTests`](../../tests/Architecture.Tests/TranslatedCallTests.cs).

Read the rows of a query that a package sends to a server with ADO.NET through `DriverRows`, and a
single value through `DriverCallCancellation.ExecuteScalarAsync`. A synchronous call, such as one in
an interceptor that EF calls synchronously, has no token and needs no helper. `DriverRows` reads
every row, because SqlClient drops a failure that arrives after the rows that were read. Closing the
reader is part of the read: its failure goes through the helper too, and never replaces the failure
of the read. On SQLite nothing fails after the last row, so a reader that reads to the end, or runs
in a transaction, can be closed without the helper.

**Check:** the test of such a call cancels the caller inside it, throws each failure that its helper
translates, and asserts the type, the caller's token and the inner exception. Review finds a call
that lacks the helper.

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
rethrow it, to report [the caller's cancellation](#exception-types), to wrap a failure whose outcome
the caller must know is uncertain, or at the top of a worker. Let the caller's cancellation through,
unless the operation's documented result reports it. **Check:** review.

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
