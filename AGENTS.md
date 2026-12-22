# Repository instructions

Read [the repository workflow](docs/conventions/repository.md) before choosing scope,
staging, preparing a pull request or committing. Preserve the user's staged review snapshot;
stage only task-owned changes when delivering an authorized pull request.

## Library and sample work

- Before changing C# code, read [the .NET conventions](docs/conventions/dotnet.md).
- Before architecture, dependencies or public interfaces, read [the design](docs/design.md)
  and [library design conventions](docs/conventions/library-design.md).
- Before changing shared terminology, read [the glossary](CONTEXT.md). Keep it to resolved
  definitions; implementation decisions belong in design documents and ADRs.
- Deliver one reviewable capability with executable consumer usage and relevant proofs.
  Public library interfaces and implementations receive line-by-line maintainer review in the PR.
- Keep business rules and module Contracts in their consuming application. Before 1.0,
  Gloaming-owned stored formats may change without retained-data compatibility; do not add
  fixtures or repairs for data written by earlier Gloaming versions. Consumers own their migrations.
- Record settled architecture choices in docs/adr/. Proposed interfaces remain proposals
  until reviewed.
- For application initialization, new modules or durable handoff, start with the
  [modular monolith patterns](modular-monolith-patterns/README.md). These are application
  guidance, not a required Gloaming runtime.

## Work intake and review

- Before assessing a report or finding, writing a brief, or starting work, read
  [Work intake and delivery](docs/agents/issue-tracker.md).
- For domain modeling or architecture decisions, read [Domain docs](docs/agents/domain.md).
- Before asking the maintainer anything or handing over a change, read
  [Working with the maintainer](docs/agents/owner-collaboration.md): what to ask, how to batch
  requests, and the review package every change carries.

## Delivery

One change is one Orca workspace, one branch and one pull request, handled by one chat.

1. [`orca.yaml`](orca.yaml) prepares each new workspace. Name the branch with a semantic prefix
   (`feat/`, `fix/`, `test/`, `docs/`, `refactor/`, `chore/`) and a kebab-case description.
2. Implement, run the checks the change needs, and open a draft pull request with `gh`. On the
   maintainer's machine `gh` is signed in as the `oxface-agents` app; never use another login.
3. Start a reviewer in the same workspace: `orca orchestration worker-start --worktree current
   --agent codex --model gpt-6.2-astra --effort high --spec-file <brief>`. The brief names the
   change, the exact head and what to check. Fix the findings, then have the same reviewer recheck
   with `orca orchestration send --to dispatch:<id>`. When Codex has reached its usage limit, stop
   that worker and retry the task with `--retry-of <dispatch> --agent claude --model claude-opus-5-6
   --effort high`; say in the review package which model reviewed.
4. When the review approves the current head, mark the pull request ready, which starts CI, and wait
   with `gh pr checks --watch`. After two failed fixes, ask the maintainer.
5. When CI is green, set the workspace to In review (`orca worktree set --worktree active
   --workspace-status in-review`) and hand over the review package. The maintainer comments on the
   diff in Orca. Fix every note, have the reviewer recheck, then push once.
6. The maintainer merges on GitHub. Stop anything the workspace still runs, such as an AppHost.

## Documentation and handoff

Public documentation describes current setup, architecture, decisions, guarantees and limits.
Library contracts belong beside their source; application patterns belong in their own folder.
Research, comparisons, plans, execution reports and local work queues belong in ignored
docs/internal/. Consult that directory only when it exists and the current task needs its
working context; published documentation must stand alone without it.

Report the outcome, relevant checks, review-worthy files and remaining gaps. Distinguish
fresh test results from earlier evidence and proposed behavior. Identify reusable mechanisms
and consumer-owned policy. State when a change establishes no new reusable mechanism.
The maintainer reviews and performs merges; agents do not merge or enable auto-merge.
