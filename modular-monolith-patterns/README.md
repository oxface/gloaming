# Modular monolith patterns

Apply these documents to a consuming application's repository. They describe a preferred
structure and implementation process, not a generated template or required Gloaming runtime.
The documents can be read in place or copied as one folder; implementation instructions
use sibling documents and public library contracts.

## Install the skill

The npm distribution is `@oxface/modular-monolith-patterns`; its first public version is
0.1.0. Select a published version, then run from the consuming repository:

```sh
npx --yes @oxface/modular-monolith-patterns@VERSION install --dry-run
npx --yes @oxface/modular-monolith-patterns@VERSION install
```

Installation creates `.agents/skills/modular-monolith-patterns/` with `SKILL.md` and all
supporting documents. `--target PATH` selects another explicit skill directory. `--update`
replaces an unchanged managed installation after review; edited, unmanaged or additional files
are preserved through a conflict. Symlink destinations/ancestors are rejected. Installs and dry
runs alike first refuse a destination ancestor that is not a directory. On Linux and macOS they
also refuse an ancestor owned by another user (root may own it) or writable by other users without
the sticky bit; group write is accepted only for the user's primary group, such as a per-user
private group. The check reads permission bits only, not access control lists. Missing parent
folders are then created one at a time without group or world write, and each is checked. Where
the primary group is shared, keep the destination's ancestors free of group write. Dry runs
create no destination folders. The installer changes no project manifests, agent instructions or
Git index. Reload the consuming agent's skill discovery when needed.

The bundle is built from these source documents, with repository links pinned to its source
revision. Installation performs no network fetch; npm obtains the package first. Node24 is
the supported runtime, and the packed-package installation proofs currently run on Linux.
See [release delivery](https://github.com/oxface/gloaming/blob/main/docs/releases.md) for
publication and [local checks](#develop-the-distribution) for validating package candidates.

A request can be as small as:

> Explore the documentation in /modular-monolith-patterns and apply it to this repository.
> Start with modules X (AggregateA, AggregateB) and Y (AggregateE with event sourcing).

## Start here

1. Inspect the target repository's instructions, solution, tooling, existing architecture and
   working changes. Establish the application name, requested modules/aggregate roots, persistence
   choice per aggregate and the first behavior to prove. Preserve unrelated work.
2. Read [structure](structure.md). Adapt an existing application toward the boundaries; keep
   working public behavior and current project conventions unless the request changes them.
3. For initialization or missing host infrastructure, follow [bootstrap](bootstrap.md).
   For a selected .NET/React/Vite browser application, also follow the
   [stack profile](dotnet-react-vite.md); API and worker applications use the general steps.
   For requested modules/aggregates, follow [modules](modules.md) and the relevant persistence
   branch. Follow [messaging](messaging.md) when durable handoff or command receipts are selected. For Kafka transport adoption, use the
   [native Kafka recipe](kafka.md).
4. Resolve [library integration](gloaming.md) against the package versions actually being used.
   Essential contracts remain with each library. Implement one runnable path through the selected
   modules, native persistence and host.
5. Complete [verification](verification.md). Record the resulting module map, infrastructure and
   transaction ownership in the target application's architecture documentation.

For a first protected state-stored module, follow the [first-module walkthrough](first-module.md).
It connects package selection, HTTP context, native persistence, audit and the first acceptance
checks using existing executable examples.

The target repository's instructions and explicit user decisions take precedence over these
defaults. Ask for missing decisions that change business meaning or require credentials; continue
independent setup while those answers are pending. State ordinary technical assumptions clearly.

## Interpret the request

The example selects two modules, not three projects for three aggregates:

| Module | Aggregate roots        | Persistence                                        |
| ------ | ---------------------- | -------------------------------------------------- |
| X      | AggregateA, AggregateB | Native state-stored EF by default                  |
| Y      | AggregateE             | Event-sourced aggregate with required inline state |

Each module owns a context, schema, migrations and named connection. Aggregate boundaries stay
inside their module; another module calls its Contracts. A module can mix persistence styles
when explicitly required. API style is an application choice; match the existing style, using
minimal APIs for a new HTTP host unless requested otherwise.

When only aggregate names are supplied, establish the named boundaries and a minimal labelled
create/load example. Keep business invariants and additional process stages tied to actual
requirements. A timer, saga, broker or cross-module write is not implied by having two modules.

## Completion

The requested modules are registered and reachable through real application operations.
Chosen persistence and migrations work; required identity/tenant context is established; tests
prove accepted/rejected work, isolation and rollback. The report names commands actually run,
remaining configuration and unsupported behavior. An empty project graph alone is not completion.
The browser stack profile adds tooling, generated-client and isolated browser acceptance checks;
these documents remain implementation guidance, not an installable template.

## Develop the distribution

```sh
npm ci --prefix modular-monolith-patterns --ignore-scripts
npm --prefix modular-monolith-patterns run check
```

Run from the Gloaming checkout. The checks compile the installer, build the reference bundle,
pack an actual tarball, and install/test that tarball in separate temporary consumer repositories.
To keep the tested tarball, run `npm --prefix modular-monolith-patterns run pack:check -- DIRECTORY`
with an absolute, empty output directory. This is also the release workflow's preparation command.
It refuses an output path containing a symbolic link, a directory owned by another user (root may
own ancestors) or a directory that other users can write without the sticky bit, and it checks
the output directory again before copying the tested tarball into it. The build reads
only regular files as package documents and license, and replaces the copied `LICENSE` instead of
writing through an existing link.
The package contains no runtime npm dependencies or install lifecycle hooks. Local bundles
record dirty-source status; hosted release preparation requires the clean, exact candidate commit.
