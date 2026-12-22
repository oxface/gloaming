# Repository workflow

## Reviewable changes

Deliver one coherent outcome with implementation, consumer usage, relevant tests in the owning
suite and documentation. Keep the repository valid and the change understandable in one review.
Public library interfaces and implementations receive line-by-line maintainer review in the PR.
Use [library design conventions](library-design.md) when changing a capability boundary.

Work on topic branches and integrate through pull requests. Preserve a user's staged review
snapshot; for authorized PR delivery, stage only task-owned changes in the task's isolated
worktree and publish the topic branch to its own remote branch.

## Validation and compatibility

Run checks appropriate to the change and complete required repository checks. Explain what
was actually executed and its limits. Tests for native providers, package smoke and
process recovery protect different boundaries; test presence or a matching count proves
no execution.

Before 1.0, Gloaming-owned stored formats may change without retained-data compatibility, as
[package compatibility](../compatibility.md#pre-10-versions) tells consumers. Add no test,
fixture, proof or repair for data written by an earlier Gloaming version. While Gloaming is
pre-release, each sample context, in Wholesale and in the family samples, keeps a single
migration: regenerate it on a model change instead of adding another.
Moving or removing projects must account for linked inputs, suite names,
documentation and unique proof obligations. Assess required gaps before declaring a
capability complete; successful substeps do not close its remaining adoption or deployment work.

## Repository scripts

Use TypeScript for new durable repository scripts and proof harnesses. Document their runtime
and invocation, and verify types and formatting. Preserve unrelated existing scripts.

## Documentation

Public documentation covers current setup, accepted decisions, architecture, conventions,
guarantees and limitations. Library contracts live beside their source. The
[application patterns](../../modular-monolith-patterns/README.md) describe consumer structure
and implementation tasks. Link to current source and proof owners when examples help.

Store research, comparisons, proposals, plans, execution logs and local work queues in ignored
docs/internal/. Consult that directory only when it exists and the current task needs its
working context. Public guides and package READMEs must work in a clean checkout without it.
Keep essential consumer obligations and supported limitations in the public contract even
when their discussion is internal.

## Pull request handoff

Report the outcome, relevant verification, review-worthy files, limitations and remaining gaps.
Distinguish reusable mechanisms from consumer policy, and fresh results from historical evidence.
State when a change establishes no new reusable mechanism.

Authorization to deliver a task as a pull request includes committing the task's changes,
pushing its topic branch, and opening or updating a draft PR. No separate maintainer
approval of the diff is required before commit or push. For explicitly local-only work,
leave the tested diff uncommitted and include the staged and unstaged state in the handoff.

Use a draft PR while the change and its agent review are in progress. Hosted CI does not allocate
runners for drafts. After the agent review approves the exact head, or the
[Delivery steps](../../AGENTS.md#delivery) let the change skip it, the implementing agent marks
the pull request ready, which starts CI, and hands it to the maintainer when CI passed. The
authors of invited pull requests mark their own ready. For an external fork, the maintainer
reviews the diff, including any workflow and build changes, before approving a run.
Run fork validation only on standard GitHub-hosted runners with read-only credentials and no
repository secrets.

`ci / required` must actually pass for the current PR head before completing PR delivery.
Use the same required check for maintainer and invited PRs. Choose any wider validation by
the risk of the change, not by its author. Report checks that did not run or did not pass.
The maintainer reviews outside patches and performs all merges; agents must not merge or
enable auto-merge.
