# Working with the maintainer

The maintainer works asynchronously and is often away while agents work. Agents decide routine
matters themselves, collect what needs the maintainer into batches, and hand each change over as a
review package that can be judged without local testing. The maintainer adjusts this policy; update
this file when they do.

## What to ask the maintainer

Ask only about:

1. **Product decisions:** consumer-visible behavior, defaults, and scope beyond the agreed brief.
2. **New technical patterns or mechanisms:** a new cross-cutting mechanism, convention or
   architectural approach, and changing or reversing an accepted [ADR](../adr/). A local helper or a
   refactor within existing patterns is not one.
3. **New libraries, frameworks or tools:** any new direct dependency, including development tooling
   and GitHub Actions, and a major version update that forces a migration. Minor and patch updates
   are not.
4. **One-way doors:** deleting data outside disposable environments, force-pushing, public releases,
   tags or publication, licence changes, accepting a security risk, and spending beyond an
   established limit.
5. **Breaking public API changes** to any published package.

Decide everything else: record the choice and its rationale, keep working, and list it in the
review package under "Decisions made for the maintainer" so the maintainer can overrule it. When
unsure, choose the more reversible option. A question already answered by repository docs, an ADR
or a recorded decision is not an ask.

## When work waits for the maintainer

- An ask from the list above.
- A change ready for review: its review package is complete and the agent review passed on the
  exact head, or the [Delivery steps](../../AGENTS.md#delivery) let it skip that review.
- A manual operation agents can't perform: elevated commands, GitHub actions reserved for the
  maintainer (approvals, merging, settings, secrets), credentials or access. Give the
  exact command, why an agent can't run it, and what it unblocks.
- Stuck work: retries are exhausted, or two distinct fix attempts failed, and no agent can resolve
  it.
- A request to or from another project, such as a consumer capability request. The maintainer
  routes it.

Unfinished agent work is a dependency between work items, not a maintainer block.

## Batch requests

- **Record at once, notify later.** Mark each ask on the work item as soon as it arises, so the
  record stays accurate. Only the message to the maintainer waits.
- **Send one digest at a natural stop:** every tracked work item is done, waiting on the
  maintainer, or waiting for maintainer review.
- **Send early when** an answer unblocks the critical path or three or more work items; the
  remaining work will take more than about two hours while something waits; an item is security-
  or time-sensitive; or the oldest pending item has waited 24 hours.
- **Between digests,** keep every unblocked item moving and prepare cheap groundwork for the
  recommended option. Don't send per-item notifications that bypass the digest.

Order the digest as follows, sorting each part by how much it unblocks:

1. Decisions: one table (item, the question in plain words, options with the recommendation first,
   what it unblocks) and a copyable one-line answer.
2. Review packages, in merge order.
3. Manual operations as exact commands.
4. Status of running and finished work, marked "no action needed".
5. Calibration: decisions taken that might belong on the ask list, and asks that could have been
   skipped.

## Review package

A slice groups related changes into one reviewable change and one PR. Keep slices independent of
other open PRs. One that depends on an unmerged PR waits for its merge. Present a slice only after
its agent review passed on the exact head, unless the
[Delivery steps](../../AGENTS.md#delivery) let it skip that review. An approval and its evidence
also cover a later head that only merges `main` without conflicts; when `main` changed something
the change relies on, the reviewer rechecks. Each package contains:

1. **A report in the PR body,** following the [pull request handoff](../conventions/repository.md#pull-request-handoff):
   - affected behaviors: new, changed and removed, in consumer terms;
   - ADRs added, edited or retired, with links;
   - new mechanisms, patterns and dependencies, citing the maintainer's approval;
   - decisions made for the maintainer;
   - what was not tested;
   - merge danger: whether the change is reversible and what it can affect;
   - files that deserve a line-by-line read, including every public interface change;
   - merge order relative to other open PRs.
2. **A ready PR** with its exact head commit and `ci / required` passing on it.
3. **Evidence** for every new or affected behavior, produced on that exact head:
   - failing-then-passing test runs for the changed behavior;
   - a consumer usage example and the public API diff: the change to each touched package's
     [`PublicAPI.Unshipped.txt`](../conventions/dotnet.md#public-api-files);
   - when the [Wholesale sample](../../samples/Wholesale/) changes visibly, Playwright screenshots or
     a short video recorded against its isolated AppHost, using seeded test data only.

Evidence lets the maintainer review without testing by hand and shows that the agent actually
exercised the change. A change without evidence isn't ready; list the missing checks as not run
instead of presenting it. Keep screenshots and videos in ignored local storage or on the work
item, not in the public PR.

## In Orca

A workspace's chat batches its own asks and hands over its own change. A chat that coordinates
several workspaces sends one digest for all of them, and their agents report to it. Hand over a
change by setting its workspace to In review and giving the review package in the chat, with the
pull request and its head. Keep evidence files until the pull request is merged.
