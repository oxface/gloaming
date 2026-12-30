# Repository instructions

Read [the repository workflow](docs/conventions/repository.md) before choosing scope,
staging, preparing a pull request or committing, and before starting or closing a
repository-wide review.

## Library and sample work

- Before changing C# code, read [the .NET conventions](docs/conventions/dotnet.md).
- Before architecture, dependencies or public interfaces, read [the design](docs/design.md)
  and [library design conventions](docs/conventions/library-design.md).
- For application initialization, new modules or durable handoff, start with the
  [modular monolith patterns](modular-monolith-patterns/README.md). These are application
  guidance, not a required Gloaming runtime.

## Work intake and review

- Before assessing a report or finding, writing a brief, starting work, or changing an issue's
  labels, read the [Issue process](docs/agents/issue-process.md) and
  [Work intake and delivery](docs/agents/issue-tracker.md).
- For shared terminology, domain modeling or architecture decisions, read
  [Domain docs](docs/agents/domain.md).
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
   the two and closes the issue on merge. The issue's labels are yours to set, as the
   [issue process](docs/agents/issue-process.md) says: `in-progress` now, `in-review` in step 5.
3. **Agent review.** A fresh reviewer in a separate session reviews the change, never the
   implementer's own chat. Start it in the same workspace, with a brief that names the change, the
   exact head and what to check:
   `orca orchestration worker-start --worktree current --agent codex --model gpt-6.3-astra --effort
   high --spec-file <brief>`. Fix the findings and have the same reviewer recheck the new head:
   `orca orchestration send --to dispatch:<id> --subject <title> --body <what changed>`.
   When Codex is at its usage limit, start an Opus reviewer at once instead of waiting, even if
   Opus implemented the change:
   `orca orchestration worker-stop --dispatch <id>`, then `orca orchestration worker-start --task
   <task> --retry-of <id> --agent claude --model claude-opus-5-6 --effort high`.
   The review package names the model that reviewed. When one chat coordinates several workspaces,
   read [how that changes these steps](docs/agents/owner-collaboration.md#in-orca).
   Skip this step only when the pull request changes nothing but the wording of documentation or
   agent instructions, and the maintainer has already approved that wording or rule. Say in the
   review package that the review was skipped. Everything else needs it.
4. **CI.** When the reviewer approved the current head, or step 3 lets you skip the review, check
   that the head contains the current `main`: CI can otherwise test the change merged with an older
   one. If `main` has moved, merge `origin/main` into the branch and push, and check
   [whether the approval still covers the head](docs/agents/owner-collaboration.md#review-package).
   After opening a draft or pushing to one, first wait until `gh run list --workflow CI
   --commit <head>` shows the skipped run this started: GitHub reads `ci / required` from the newest
   run on the commit, and a skipped run that appears after the passing one leaves the check waiting
   until a new head arrives. For the same reason, never move a ready pull request back to draft on
   the same head. Then mark the pull request ready. The same command lists the run this starts; it
   can take a few seconds to appear, and the skipped runs do not count. Wait with `gh run
   watch <run> --exit-status --interval 30`. CI passed when `gh pr checks --required` shows `ci /
   required` passing on that head. When a test fails at random, rerun the failed jobs of the newest
   run (`gh run rerun <run> --failed`) and report the test. For a failure your fix does not clear,
   follow [when to ask](docs/agents/owner-collaboration.md#when-work-waits-for-the-maintainer).
5. **Maintainer review.** Set the workspace to In review (`orca worktree set --worktree active
   --workspace-status in-review`) and hand over the review package in the chat. The maintainer comments
   on the diff in Orca. Fix all notes together.
6. **Merge.** The maintainer approves and merges on GitHub. Watch for the merge in the background
   with `gh pr view <number> --json state` once a minute, then continue with the work that waited
   for it. If it was closed instead, ask. Stop anything the workspace still runs, such as an
   AppHost.

Every new head, whether it fixes a finding, CI or a maintainer's note, needs `ci / required` again
before the next handover. It also needs the agent review again, unless an
[approval covers it](docs/agents/owner-collaboration.md#review-package) or the whole pull request
still meets the conditions in step 3 for skipping it. Push once per round, after any recheck.

<!-- shared-delivery:end -->

## Documentation and handoff

Before writing documentation or a handoff, follow
[documentation](docs/conventions/repository.md#documentation) and the
[pull request handoff](docs/conventions/repository.md#pull-request-handoff).
The maintainer reviews and performs merges; agents do not merge or enable auto-merge.
