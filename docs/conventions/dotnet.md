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
