# .NET conventions

## Statement spacing

Use a blank line after initial argument/exception guards, before the main operation.
Separate a completed control-flow block from the next independent statement with a blank
line, including after loops. Keep connected clauses (`else`, `catch`, `finally`) together;
do not add a blank line before the enclosing block's closing brace or a connected delimiter.
Use the same separation after an unbraced guard that throws or returns.

CSharpier formats syntax and preserves these statement-level separators, but its configuration
does not provide an option to insert them automatically. Apply this convention when editing
code; it does not authorize repository-wide reformatting.

## Enum values

Assign every enum member an explicit numeric value, starting at 1. Reserve 0 for invalid
or uninitialized data; it must not represent a valid domain state, including anonymity.
Keep assigned numbers stable when adding or reordering members. Changing persisted numbers
requires an explicit data migration.

Explicit numbering does not prevent a cast or deserializer from producing 0 or another
undefined value. Validate enum values at external-input and persistence boundaries before
accepting them as valid application state. The context factories expose named actor
construction rather than accepting a caller-supplied enum value.

## Public API files

Each shipping package lists its public API in the `PublicAPI.Unshipped.txt` beside its project
file. [PublicApiAnalyzers](https://github.com/dotnet/roslyn/blob/main/src/RoslynAnalyzers/PublicApiAnalyzers/PublicApiAnalyzers.Help.md)
fails the build when a public or protected symbol is missing from the file (RS0016) or a listed
entry no longer exists (RS0017). Update the file in the same commit as the API: add entries
with `dotnet format analyzers <project> --diagnostics RS0016`, or the IDE's code fix, and delete
the entries of removed or changed symbols. Signatures carry nullability (`string!`, `string?`).
The file's diff is the public API diff that a pull request presents for review.

Until 1.0 every entry stays in the unshipped file, so a removal deletes its line and a release
moves nothing. The analyzer also requires a shipped file; all packages share the empty
[`src/PublicAPI.Shipped.txt`](../../src/PublicAPI.Shipped.txt). RS0026 and RS0027, which keep a
shipped API binary compatible when optional parameters are added, are off until then. At 1.0
each package moves its entries into its own shipped file and the two rules are turned on.

## Positional parameters

Give every positional parameter of a public record in a shipping package a `<param>` tag on the
record. The compiler reports a missing tag only when another parameter of the same record has
one, so the [architecture tests](../../tests/Architecture.Tests/PublicDocumentationTests.cs)
check every package's documentation file. Document the primary-constructor parameters of a public
class the same way; compiled metadata doesn't identify them, so no test checks them.

## Delegates, tuples and attributes in public signatures

Don't put a delegate or a tuple in a public signature for convenience when a named interface,
native dependency injection or a record is as simple. These rules apply to every public or
protected member of a shipping package.

- **R1 Delegates.** A public signature contains a delegate only as:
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
  delegate type.

- **R2 Tuples.** No tuple in a public signature. Name the shape with a record.
- **R3 Attributes.** No custom attribute for discovery or registration; register explicitly.
  An attribute is allowed where the host framework's metadata model is attribute-shaped, such as
  ASP.NET Core endpoint metadata.

The [architecture tests](../../tests/Architecture.Tests/PublicApiShapeTests.cs) check every
shipping package by reflection. They accept kind 1 by parameter name and type, kind 2 as
`Expression<…>`, and kind 3 for members that override or implement a framework member and for the
framework delegates the test names, today only `RequestDelegate`. Kind 4,
and any other exception the maintainer accepts, needs an entry in the test's
[allowed list](../../tests/Architecture.Tests/PublicApiShapeTests.Allowed.cs) with one reason.
An entry for a member that is due to change names the work item that changes it, and that change
removes the entry; the test fails while an entry names a member that no longer breaks a rule.

## Exceptions

Throw a BCL type where one fits: `ArgumentException`, `InvalidOperationException`,
`OperationCanceledException`, `TimeoutException`.

- **R9 Exceptions.** Declare an exception type only when a caller catches it to act differently or
  reads its properties. The type:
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

The event-sourcing operations that own their transaction, `ProjectionRunner` and
`AggregateRegenerator`, return their outcomes as result values and throw failures and cancellation,
after cleanup. A commit that began without acknowledgment throws `CommitNotConfirmedException`,
because the caller must not repeat the operation blindly. A cleanup failure never replaces the
operation's own failure; beside an acknowledged commit, the result carries it. Messaging's
operations have their own failure and cancellation rules, in
[ADR 0009](../adr/0009-transactional-outbox.md) and [ADR 0010](../adr/0010-durable-inbox.md).

The [architecture tests](../../tests/Architecture.Tests/PublicExceptionTests.cs) list every public
exception of the shipping packages with its base, and check by reflection that each is sealed, has
only public constructors, doesn't derive from `AggregateException` and names its reason enum
`Reason`. Adding an exception or changing its base updates that list.
