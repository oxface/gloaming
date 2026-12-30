# Libraries and tools

These are the choices the patterns make where several libraries would work, each with its reason.
They are defaults: an application that already has a working choice keeps it.
[.NET, React and Vite](dotnet-react-vite.md) owns the front-end libraries.

## No mediator, no messaging framework

Use ASP.NET Core and EF Core directly, and [Gloaming](gloaming.md) where work must survive a crash.

- **A mediator adds a step without adding a boundary.** The host already calls a module through an
  interface in its Contracts. The compiler checks that call, and an editor finds its implementation.
- **An in-process bus loses its messages when the process stops.** Call the other module, or send a
  [durable message](messaging.md#choose-by-need).
- **A messaging framework brings its own runtime.**
  [Wolverine](https://wolverinefx.net/tutorials/modular-monolith.html), for example, has its own
  handler discovery, outbox and transports. It would replace Gloaming's messaging, not add to it.
- **Licences.** MediatR is under the
  [Reciprocal Public License or a commercial one](https://github.com/LuckyPennySoftware/MediatR/blob/main/LICENSE.md),
  and MassTransit is [commercial from version 9](https://masstransit.io/introduction).

## Validate input at the edge

Use the [validation built into minimal APIs](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/validation)
for the shape of a request: what is required, lengths, ranges.

```csharp
builder.Services.AddValidation();
builder.Services.AddProblemDetails();

// In Contracts:
public sealed record PlaceOrder(
    [Required, StringLength(20)] string Reference,
    [Required, MinLength(1)] IReadOnlyList<OrderLine> Lines,
    [Required] Address ShipTo);
```

An invalid value answers 400 and names the field, also inside a nested record or a list
(`ShipTo.City`, `Lines[0].Quantity`). The handler does not run. Two mistakes give no error:

- Without `AddProblemDetails` the answer has the same fields, but its content type is
  `application/json` instead of `application/problem+json`.
- `AddValidation` works for the project that calls it. Endpoints mapped in another project can run
  unchecked. Give each project that maps endpoints an extension method that calls `AddValidation`,
  and call it from the host.

The module still checks its business rules, because another module's call does not pass this edge.
Add a validation library only when a rule about shape is too complex for attributes.

## Return expected failures as a closed result

A failure that the caller must handle, such as "not found" or "out of stock", is a case of the
operation's result in Contracts. Exceptions are for what nobody expects.

```csharp
public closed record PlaceOrderResult
{
    public sealed record Placed(Guid OrderId) : PlaceOrderResult;
    public sealed record OutOfStock(string Sku) : PlaceOrderResult;
    public sealed record NotFound : PlaceOrderResult;
}

// In the host:
return result switch
{
    PlaceOrderResult.Placed placed => TypedResults.Ok(placed.OrderId),
    PlaceOrderResult.NotFound => TypedResults.Problem(statusCode: 404),
    PlaceOrderResult.OutOfStock stock => TypedResults.Problem(
        statusCode: 409, title: $"{stock.Sku} is out of stock."),
};
```

[`closed`](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/keywords/closed)
(C# 15) tells the compiler that there are no other cases. When one is added, every switch that
misses it gives warning CS8509, also in another project; treat warnings as errors. Leave out the
`_` arm, which would hide the warning. Before C# 15, write `abstract` instead. The switch then needs
a `_` arm that throws, and a missed case shows only at run time.

Always map the result to a response. Returned as it is, its JSON does not say which case it is, and
the OpenAPI schema is an empty object.

Wholesale's
[`ProfileChangeResult`](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/modules/Sales/Sales.Contracts/ProfileChangeResult.cs)
and [its endpoint](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/Api/Endpoints/CustomerProfileEndpoints.cs)
are a compiled example of the `abstract` form.

## Test boundaries between types with ArchUnitNET

The host references a module's implementation to register it, so the compiler cannot stop an
endpoint from using what is public there. An [ArchUnitNET](https://archunitnet.readthedocs.io/en/latest/)
test can:

```csharp
private static readonly Architecture Application =
    new ArchLoader().LoadAssemblies(Orders, Server).Build();

[Fact]
public void Endpoints_InTheServer_DependOnNoModuleImplementation() =>
    Types().That().ResideInNamespace("App.Server.Endpoints")
        .Should().NotDependOnAny(Types().That().ResideInAssembly(Orders))
        .Check(Application);
```

[`SampleModuleBoundaryTests`](https://github.com/oxface/gloaming/blob/main/tests/Architecture.Tests/SampleModuleBoundaryTests.cs)
has this rule for Wholesale. Which modules may use each other is a question about references. The
[module map test](structure.md#module-map) answers it.

## .NET 11 or 10

Start a new application on .NET 11. Gloaming's packages
[need it](https://github.com/oxface/gloaming/blob/main/docs/compatibility.md), and `closed` comes with
it. An application on .NET 10 that uses no Gloaming package can stay there, but gains no time:
[support for both](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) ends on
14 November 2028.

## One version per npm package

`Directory.Packages.props` holds each NuGet version once. A
[pnpm catalog](https://pnpm.io/catalogs) in `pnpm-workspace.yaml` does the same for npm:

```yaml
catalogMode: strict

catalog:
  react: 19.3.1
  typescript: 7.1.2
```

A `package.json` then says `"react": "catalog:"`. If one tool needs another version, give it a
[named catalog](https://pnpm.io/catalogs#named-catalogs). With `strict`, `pnpm add` refuses another
version. A version written into a `package.json` by hand still installs, so look for one in review.
Renovate [reads catalogs](https://docs.renovatebot.com/modules/manager/npm/).

## Imports between portals and packages

A portal imports no other portal, and a shared package imports no portal. One Oxlint rule at the
root ([`no-restricted-imports`](https://oxc.rs/docs/guide/usage/linter/rules/eslint/no-restricted-imports))
says both, because no file may import a portal from outside. Name every portal in it:

```json
"no-restricted-imports": ["error", { "patterns": [{
  "regex": "^@app/(shop|staff)(/|$)|/(shop|staff)/src/",
  "message": "Move code that portals share to a package under src/packages/."
}] }]
```

It refuses the package name and a relative path into the portal's `src/`, for values, types,
re-exports and `import()`. Review still has to catch a relative path to a portal's other files, and
the type form `import("…").X`.

## When to add Nx

Start with plain `dotnet` and `pnpm` commands. They run everything and need no configuration.
Add [Nx](https://nx.dev/docs/technologies/dotnet/introduction) when a full check is too slow to run on
every change, or when a second portal arrives. It reads the references in `.csproj` files as well as
in `package.json`, so it can run only the checks that a change affects, in both languages.

Measure before you rely on it. On the same commit, time a full run with the plain commands and the
run that Nx selects, and repeat both, because two runs of the same tests can differ by minutes. Keep
Nx when it saves more than that difference, and record the numbers with the decision. Measure again
when the shape of the repository changes.

Its cache needs care: a check whose inputs are incomplete is skipped although something changed. Nx
can also check imports by project tag, but its rule for Oxlint is
[experimental](https://nx.dev/docs/features/enforce-module-boundaries), so keep the import rule
above.

## When to share a CI workflow

Start with one workflow in the application's repository that calls its root commands. Add a script
to CI only when no platform feature or common action does the work, and write the reason beside it.
While there is one repository, a shared workflow only adds a version to keep up to date. It earns
its place with a second repository on the same stack, which would otherwise copy the jobs: copies
drift apart.

[`oxface/workflows`](https://github.com/oxface/workflows) is the one Gloaming uses, for .NET and
Node.js. Each repository keeps its own commands and calls the same jobs. The
[adoption guide](https://github.com/oxface/workflows/blob/v2.0.0/docs/adoption.md) says which
commands those are, how to call the workflow and what stays in each repository.
