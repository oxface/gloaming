# Repository workflow

Review enforces each rule on this page unless its **Check** says otherwise.

## Reviewable changes

Deliver one coherent outcome with implementation, executable consumer usage, relevant tests in the
owning suite and documentation. Keep the repository valid and the change understandable in one review.
Public library interfaces and implementations receive line-by-line maintainer review in the PR.
Use [library design conventions](library-design.md) when changing a capability boundary.

A change that touches every package (public API files, a rename, formatting) is handed over alone,
with no other pull request ready. While several pull requests are open, the only documentation a
code pull request edits is its package README, its family's guides and XML documentation, and text
that a check keeps equal to code, such as the example in the root README; ADRs,
[package compatibility](../compatibility.md) and the changelog are changed by a documentation pull
request. A pull request with a breaking change also adds its own rows to
[upgrading](../upgrading.md). **Check:** `npm run verify` compares the example in the root README
with its sample; review for the rest.

Work on topic branches and integrate through pull requests. Preserve a user's staged review
snapshot; for authorized PR delivery, stage only task-owned changes in the task's isolated
worktree and publish the topic branch to its own remote branch.

## Commit messages

The release notes are built from commit messages and are meant to list only library changes. A
breaking commit and a `revert` are listed whatever their type or scope
([changelog selection](../releases.md#changelog-selection)). Commitlint checks the
[form of a message](../../eng/repository/README.md#commit-messages); these rules are for review,
and Commitlint also checks the shape of a breaking footer.

- Never use `feat`, `fix` or `perf` for work that does not change a shipped package.
- Mark a commit breaking, with `!` or a `BREAKING CHANGE:` footer, only when a consumer of a
  package must act. For additions to the public API,
  [package compatibility](../compatibility.md#pre-10-versions) says which ones count.
- A breaking entry is one line that says what a consumer changes; the detail belongs in the
  pull request. Commitlint accepts one footer of one paragraph, which starts on the marker's line
  and may wrap, and refuses a blank line, an indent, a `-` or `*` list or a `####` heading in it.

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

### Package validation

`dotnet pack` compares each package's public API with the release on nuget.org that
`GloamingPackageBaselineVersion` in [`src/Version.props`](../../src/Version.props) names, and fails
on a change that the SDK's
[package validation](https://learn.microsoft.com/en-us/dotnet/fundamentals/apicompat/package-validation/overview)
counts as breaking, such as a removed member or an optional parameter added to an existing method.
It does not see behaviour or stored formats. A suppression in the package's
`CompatibilitySuppressions.xml` is right in two cases, and the pull request that makes the change
adds it:

- The break is intended. The pull request has the breaking footer.
- The report is of an addition that
  [package compatibility](../compatibility.md#pre-10-versions) does not record as breaking, such as
  a new member of an interface that Gloaming implements and an application only uses (`CP0006`).
  The pull request needs no footer for it.

Repair every other report in the code. To write the file, run this for the package's project and
review each entry that it adds:

```bash
dotnet pack src/Gloaming.<Family>/Gloaming.<Package> -p:ApiCompatGenerateSuppressionFile=true
dotnet csharpier format src/Gloaming.<Family>/Gloaming.<Package>
```

The second command formats the written file, which `npm run verify` checks.

The files are deleted when the [baseline moves](../releases.md#move-the-validation-baseline).
**Check:** `npm run package` and the release workflow fail on a break without a suppression and on a
suppression that matches nothing; review for whether a suppression is right, and for a new
`GloamingNewSinceBaseline` on a package that the baseline release has, which turns its comparison
off until the baseline moves.

## Repository reviews

Do not repeat a repository-wide review while accepted work from the previous one is open. The
closing check of a review's programme of work reads the difference since the reviewed commit
against the [conventions](.) and the [architecture tests](../../tests/Architecture.Tests/).
A fix adds no guard, option, abstraction or test class to recently written code unless it fixes a
defect that a failing test shows.

The programme is done when `main` is green, no accepted finding is open, no published statement is
known to be false, no draft is older than two days and every rule a review may judge by is in
`docs/conventions/` with its check.

## Repository scripts

Use TypeScript for new durable repository scripts and proof harnesses. Document their runtime
and invocation, and verify types and formatting. Preserve unrelated existing scripts. Check C#
declarations and their relationships in
[`Architecture.Tests`](../../tests/STRATEGY.md#where-a-new-test-goes). A script may look for literal
text such as container image references.

## Documentation

Public documentation covers current setup, accepted decisions, architecture, conventions,
guarantees and limitations. Library contracts live beside their source. Application patterns,
which describe consumer structure and implementation tasks, belong in
[their own folder](../../modular-monolith-patterns/README.md). Link to current source and proof
owners when examples help.

Store research, comparisons, proposals, plans, execution logs and local work queues in ignored
docs/internal/. Consult that directory only when it exists and the current task needs its
working context. Public guides and package READMEs must work in a clean checkout without it.
Keep essential consumer obligations and supported limitations in the public contract even
when their discussion is internal.

A published document describes what `main` does now. Only three may speak of the past:
[decision records](../adr/README.md), for the context of a decision and the alternatives it rejected;
the [changelog](../../CHANGELOG.md), with the GitHub releases; and [upgrading](../upgrading.md), for
what changed since the previous release. How something came to be is in Git and its pull requests, so a
document does not say what older code did, when a rule came or what a test run once measured. Work
that is still to do is an issue, not a sentence about a later release. What a running system can
meet, such as a row that an earlier version stored, is current behavior and stays.

No exception to a rule is recorded in the conventions, the test strategy or a decision record. A
rule says what it covers and holds for all of it. Code that breaks a rule is a defect: repair the
code, or correct the rule so that it states a principle that also holds for future code.

### Package READMEs

nuget.org shows a package's README alone, so every packed README has the same shape and a reader
finds the same thing in the same place in every package. Its title is the package ID, or
`Gloaming.<Family>` where the README is the family's. The text under the title, usually one
sentence, says what the package is or does. The first level-two headings are `When to use it`,
`Install`, `Example` and `Guides`, in that order and each once, and the contract of the package
comes after them under headings of its own. **Check:**
[`PackageReadmeTests`](../../tests/Architecture.Tests/PackageReadmeTests.cs) for the title, that
text follows it, and the four headings; review for the rest.

## Pull request handoff

Report the outcome, relevant verification, review-worthy files, limitations and remaining gaps.
Distinguish reusable mechanisms from consumer policy, and fresh results from historical evidence
and proposed behavior.
State when a change establishes no new reusable mechanism.

Authorization to deliver a task as a pull request includes committing the task's changes,
pushing its topic branch, and opening or updating a draft PR. No separate maintainer
approval of the diff is required before commit or push. For explicitly local-only work,
leave the tested diff uncommitted and include the staged and unstaged state in the handoff.

Open, review and hand over the pull request in the
[Delivery steps](../../AGENTS.md#delivery). The authors of invited pull requests mark their own
ready, and those pull requests pass the
[same required check](../../CONTRIBUTING.md) as the maintainer's. For an external fork, the
maintainer reviews the diff, including any workflow and build changes, before approving a run. Run
fork validation only on standard GitHub-hosted runners with read-only credentials and no
repository secrets.

Choose any wider validation by the risk of the change, not by its author. Report checks that did
not run or did not pass.
