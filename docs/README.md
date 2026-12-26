# Documentation

What is in this folder, and who it is for. The [root README](../README.md) introduces Gloaming and lists its
packages; the README beside each package has its contract.

**For applications that use Gloaming**

| Document | Read it for |
| --- | --- |
| [Package compatibility](compatibility.md) | What each package needs, what a version promises before 1.0, and what is tested on each database |
| [Upgrading](upgrading.md) | The steps of an upgrade, and what to change for a newer release |
| [Design](design.md) | Which family references which, and who owns the transaction when several families write in it |
| [Modular monolith patterns](../modular-monolith-patterns/README.md) | A structure for an application of several modules, as an agent skill |

**For work on Gloaming itself**

| Document | Read it for |
| --- | --- |
| [Development](development.md) | The layout, the build, the test and check commands, and CI |
| [Repository workflow](conventions/repository.md) | Scope, validation, commits, documentation and the pull request handoff |
| [.NET conventions](conventions/dotnet.md) | The rules for C# |
| [Library design conventions](conventions/library-design.md) | The rules for a capability, a package, SQL and transactions |
| [Decision records](adr/README.md) | Why the architecture is as it is |
| [Test guide](../tests/README.md) and [test strategy](../tests/STRATEGY.md) | Which suite holds what, and where a new test goes |
| [Releases](releases.md) | How a version is prepared, published and recovered |
| [Glossary](../CONTEXT.md) | The terms, with one definition each |
| [`agents/`](agents/) | How agents take in work, use the domain documents and work with the maintainer |
