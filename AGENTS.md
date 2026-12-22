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

<!-- shared-delivery:start. Keep this part identical in every repository; additions go outside the markers. -->

## Delivery

These steps are for agents on the maintainer's machine, which runs [Orca](https://onorca.dev).
Everyone else follows `CONTRIBUTING.md`, where there is one. One change is one Orca workspace, one
branch and one pull request, handled by one chat.

1. **Start.** Orca prepares a new workspace with [`orca.yaml`](orca.yaml). Name the branch with a
   semantic prefix (`feat/`, `fix/`, `test/`, `docs/`, `refactor/`, `chore/`) and a kebab-case
   description.
2. **Implement** and run the checks the change needs. When pull request delivery is authorized, push
   and open a draft with `gh`, which is signed in as the `oxface-agents` app. Never use another login.
   If the pull request resolves an issue, include `Fixes #N` in its description. GitHub then links
   the two, moves the issue's status along and closes the issue on merge.
3. **Agent review.** Start a reviewer in the same workspace, with a brief that names the change, the
   exact head and what to check:
   `orca orchestration worker-start --worktree current --agent codex --model gpt-6.2-astra --effort
   high --spec-file <brief>`. Fix the findings and have the same reviewer recheck the new head:
   `orca orchestration send --to dispatch:<id> --subject <title> --body <what changed>`.
   When Codex has reached its usage limit, let Opus review and say so in the review package:
   `orca orchestration worker-stop --dispatch <id>`, then `orca orchestration worker-start --task
   <task> --retry-of <id> --worktree current --agent claude --model claude-opus-5-6 --effort high`.
   Skip this step only when the pull request changes nothing but the wording of documentation or
   agent instructions, and the maintainer has already approved that wording or rule. Say in the
   review package that the review was skipped. Everything else needs it.
4. **CI.** When the reviewer approved the current head, or step 3 lets you skip the review, check
   that the head contains the current `main`: CI can otherwise test the change merged with an older
   one. If `main` has moved, merge `origin/main` into the branch and push; an approval covers a
   [merge without conflicts](docs/agents/owner-collaboration.md#review-package). Then mark the pull
   request ready. Find the run it started with `gh run list --workflow CI --commit <head>`; it can
   take a few seconds to appear, and the skipped runs a draft leaves do not count. Wait with `gh run
   watch <run> --exit-status --interval 30`. CI passed when `gh pr checks --required` shows `ci /
   required` passing on that head. When a test fails at random, rerun the failed jobs of the newest
   run (`gh run rerun <run> --failed`) and report the test. After two failed fixes, ask the
   maintainer.
5. **Maintainer review.** Set the workspace to In review (`orca worktree set --worktree active
   --workspace-status in-review`) and hand over the review package. The maintainer comments on the
   diff in Orca. Fix all notes together.
6. **Merge.** The maintainer approves and merges on GitHub. Watch for the merge in the background
   with `gh pr view <number> --json state` once a minute, then continue with the work that waited
   for it. If it was closed instead, ask. Stop anything the workspace still runs, such as an
   AppHost.

Every new head, whether it fixes a finding, CI or a maintainer's note, needs `ci / required` again
before the next handover. It also needs the agent review again, except after a merge of `main`
without conflicts or while the whole pull request still meets the conditions in step 3 for skipping
it. Push once per round, after any recheck.

<!-- shared-delivery:end -->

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
