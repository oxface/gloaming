# .NET conventions

These rules apply to the C# in this repository; a rule about public types covers the shipping
packages. Cite a rule by its name. **Check** says what enforces it: a named build diagnostic or
test, or review. Some older code predates a rule; new and changed code follows it.

Rules for packages, dependencies, registration and SQL are in the
[library design conventions](library-design.md). Rules for tests are in the
[test guide](../../tests/README.md#test-rules).

## Layout

### Statement spacing

Blank lines show where one step ends and the next begins.

Use a blank line after initial argument/exception guards, before the main operation.
Separate a completed control-flow block from the next independent statement with a blank
line, including after loops. Keep connected clauses (`else`, `catch`, `finally`) together;
do not add a blank line before the enclosing block's closing brace or a connected delimiter.
Use the same separation after an unbraced guard that throws or returns.

CSharpier keeps these blank lines but does not add them. Apply the rule to code you edit, not to
the whole repository. **Check:** review.

### One type per file

A file holds one top-level type and has its name, so a type can be found by its file. An
implementation class is not nested in a static extension class. **Check:** review.

### Private fields

Private instance fields are `_camelCase`, so a field is never mistaken for a parameter. Constants
and static readonly fields are `PascalCase`. **Check:** review.

### Constructors

Use a primary constructor for a record, and for a type that only stores its parameters. Any other
type has an explicit constructor that assigns readonly fields, because a primary constructor's
parameters are mutable and cannot carry the field prefix. **Check:** review.

## Types and members

### Sealed types

A concrete class is `sealed`; a base meant for derivation is `abstract`. A class then becomes an
extension point only on purpose. **Check:** review.

### Enum values

Assign every enum member an explicit numeric value, starting at 1. Reserve 0 for invalid
or uninitialized data; it must not represent a valid domain state, including anonymity.
Keep assigned numbers stable when adding or reordering members. Changing persisted numbers
requires an explicit data migration.

Explicit numbering does not prevent a cast or deserializer from producing 0 or another
undefined value. Validate enum values at external-input and persistence boundaries before
accepting them as valid application state. **Check:** review.

### Options

An options type is a `sealed record` with `init` members and defaults, validated where it is
accepted. Adding a setting is then not a breaking change. A type that the host binds through
`IOptions<T>` is a class with `set` members instead. A single setting is a parameter, not an
options type. **Check:** review.

### Collections

A public collection is never null: it is empty by default and typed `IReadOnlyList<T>` or
`IReadOnlySet<T>`. Callers then need no null check. **Check:** review.

### Limits

A limit is named `Max*`, and a limit that cannot be configured is a `const`. One word for one
concept lets a reader find every limit. **Check:** review of the public API file's diff.

### Context type parameter

The type parameter for a consumer's `DbContext` is `TContext` in every package. **Check:** review
of the public API file's diff.

## Asynchronous code, time and locks

### Cancellation

`CancellationToken` is the last parameter. It is optional on a method that a consumer calls and
required on a member that a consumer implements, so an implementer cannot overlook it.
**Check:** CA1068 for the position; review for the rest.

### Task by default

Return `Task`. Return `ValueTask` only where a framework interface has it or the member usually
completes synchronously, because a `ValueTask` may be awaited only once. **Check:** review.

### ConfigureAwait

Don't use `ConfigureAwait`. The libraries target ASP.NET Core and generic-host applications,
which have no synchronization context. **Check:** review; CA2007 stays off.

### Time

Library code takes the current time, delays and timeouts from `TimeProvider`, so a test can
control them. `Stopwatch` is fine for elapsed time. A time that raw SQL writes or compares
comes from the database instead ([Raw SQL](library-design.md#raw-sql)). **Check:** review.

### Locks

A lock is a `System.Threading.Lock`, not an `object`: the type states the purpose, and the
compiler warns when it is converted to another type. **Check:** review.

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
**Check:** RS0016 and RS0017.

### Glossary names

A public name uses the [glossary](../../CONTEXT.md) term for its concept, so one concept has one
word. A new concept gets its glossary entry in the same pull request. **Check:** review.

### Method verbs

The verb of an extension method tells the reader what it extends:

- `Add*` extends `IServiceCollection`.
- `Use*` extends `DbContextOptionsBuilder` or `IApplicationBuilder`.
- `Has*` and `With*` extend EF model builders, with the meaning EF gives them.
- `Configure*` applies one Gloaming feature to an EF model.

Each returns the builder it received, never `void`. **Check:** review of the public API file's
diff.

### Extension classes

An extension class is named for its feature and for what it extends, as in .NET itself:
`<Feature>ServiceCollectionExtensions`, `<Feature>ModelBuilderExtensions`. It extends one receiver
type. **Check:** review of the public API file's diff.

### XML documentation

IntelliSense shows the summary first, so `<summary>` is one sentence that says what the member
does. Limits, ordering and caveats go in `<remarks>`. Every parameter has a `<param>` tag and
every returned value a `<returns>` tag. Don't mention pull requests, issues or reviews.
**Check:** CS1591 for a missing comment; review for the rest.

### Positional parameters

Give every positional parameter of a public record a `<param>` tag on the record. The compiler
reports a missing tag only when another parameter of the same record has one. Document the
primary-constructor parameters of a public class the same way. **Check:**
[`PublicDocumentationTests`](../../tests/Architecture.Tests/PublicDocumentationTests.cs) for
records; review for classes.

### Delegates

A named interface can be registered, tested and documented; a delegate cannot. A public or
protected signature contains a delegate only as:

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
Kind 4, and any other exception the maintainer accepts, needs an entry with a reason in its
[allowed list](../../tests/Architecture.Tests/PublicApiShapeTests.Allowed.cs).

### Tuples

No tuple in a public signature. A record names the shape and its parts. **Check:**
`PublicApiShapeTests`.

### Attributes

No custom attribute for discovery or registration; register explicitly, so the consumer's code
shows what runs. An attribute is allowed where the host framework's metadata model is
attribute-shaped, such as ASP.NET Core endpoint metadata. **Check:** `PublicApiShapeTests`.

## Exceptions

### Exception types

Throw a BCL type where one fits: `ArgumentException`, `InvalidOperationException`,
`OperationCanceledException`, `TimeoutException`. Declare an exception type only when a caller
catches it to act differently or reads its properties. The type:

1. is `sealed`, and its constructors are ordinary public constructors that take exactly what the
   library passes, so a consumer's test can construct it;
2. derives from the BCL type it refines: `InvalidOperationException` for a conflict with current
   state, or for a state the operation requires and lacks. It derives from `Exception` when no
   BCL type fits: input or stored data that is not valid, a wrapped failure of delegated work, or
   an outcome that was not confirmed;
3. never derives from `AggregateException`: `Flatten` returns, and `Handle` throws for what its
   predicate leaves unhandled, a plain `AggregateException` without the type's own properties.
   Pass the original failure as the inner exception, expose a second one as a property and
   include it in `ToString`, so a log keeps both;
4. exposes identifying properties, never payload, and names the property that holds its reason
   enum `Reason`.

**Check:** [`PublicExceptionTests`](../../tests/Architecture.Tests/PublicExceptionTests.cs), which
also lists every public exception with its base; update the list with the type.

### Exception reasons

Where a caller acts differently on a condition, the typed exception carries a reason for it. The
message is for people: neither a caller nor a
[test](../../tests/README.md#assert-the-type-and-the-state) reads it to tell conditions apart.
**Check:** review.

## Telemetry

### Telemetry names

A name is a contract once a dashboard uses it. Metrics and spans are named
`gloaming.<family>.<noun>`. An attribute uses the OpenTelemetry semantic-convention key where one
exists and a `gloaming.` key otherwise. Every metric has a unit and a description, a duration
metric states its histogram buckets, and the activity source and meter carry the assembly
version. The Messaging instrumentation does not meet this rule yet. **Check:** review.
