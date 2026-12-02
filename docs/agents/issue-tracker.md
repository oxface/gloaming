# GitHub issue tracker

Issues, specs, and tickets live in GitHub Issues for `oxface/gloaming`. Pass
`--repo oxface/gloaming` to every `gh issue` or `gh pr` command. When `gh` is
unavailable, use the GitHub REST API under `repos/oxface/gloaming` with configured
credentials for writes. Exclude entries with a `pull_request` field when listing
issues via REST.

The GitHub issue forms on the default branch apply the matching category and
`needs-triage` to bug reports and enhancement requests. Issues filed without a
triage state still count as intake. Create shaped specs and tickets directly
rather than sending them through the intake forms.

## Issue operations

- Publish a spec or ticket: `gh issue create --title "..." --body-file <file> --repo oxface/gloaming`.
- Read a ticket and its discussion: `gh issue view <number> --json number,title,body,labels,comments --repo oxface/gloaming`.
- List open issues: `gh issue list --state open --repo oxface/gloaming`. Add `--label <label>` as needed.
- Apply a [triage label](triage-labels.md): `gh issue edit <number> --add-label <label> --repo oxface/gloaming`. Use `--remove-label` to remove it.
- Post a resolution: `gh issue comment <number> --body-file <file> --repo oxface/gloaming`. To close it, use `gh issue close <number> --repo oxface/gloaming`.

## Parent issues and dependencies

- Attach a child with `gh issue edit <parent> --add-sub-issue <child> --repo oxface/gloaming`.
  REST: `POST repos/oxface/gloaming/issues/<parent>/sub_issues` with `sub_issue_id`.
- Add a blocker with `gh issue edit <child> --add-blocked-by <blocker> --repo oxface/gloaming`.
  REST: `POST repos/oxface/gloaming/issues/<child>/dependencies/blocked_by` with `issue_id`.
- The REST request bodies take the linked issue's numeric database `id`, not its issue number.
  Read it with `gh api repos/oxface/gloaming/issues/<number> --jq .id`.
- List open blockers with
  `gh api --paginate repos/oxface/gloaming/issues/<child>/dependencies/blocked_by --jq '.[] | select(.state == "open") | .number'`.
  An empty result means no open blockers only if the request succeeds.
- If the tracker lacks native sub-issues, list children in the parent body and add
  `Part of #<parent>` to each child's body. If it lacks native dependencies, add
  `Blocked by: #<blocker>` to the child and check each blocker's state before starting.

## Implementation handoff

Use GitHub Issues for public reports, accepted briefs, and delivery links. Keep
unaccepted research drafts in the ignored research area. An open issue is not a
commitment to implement it.

### Research handoff

Report actionable findings as `ID · owning project · suggested decision`, then
state the finding, why it matters, and where the saved evidence or draft lives.
Say what decision you need from the maintainer. Report incomplete coverage as a
blocker; successful no-change runs stay silent.

When the maintainer asks to review a finding by ID, load its saved evidence and
draft, verify the gap against the owning contract and tests, and check for an
existing issue or PR. Recommend the next step; scheduled research and review
requests do not publish.

On an explicit publication request, remove private details and use the smallest
artifact that fits:

- **Intake:** Publish a finding that still needs shaping as `needs-triage`. Use
  `/triage` to decide its disposition.
- **One ticket:** Publish the approved problem, desired behavior, testable
  acceptance criteria, and non-goals in one `ready-for-agent` issue.
- **Multiple tickets:** Bring the finding and verified evidence into the current
  conversation. Resolve open decisions with `/grill-with-docs`, then invoke
  `/to-spec` to publish the agreed scope and `/to-tickets #<spec>` to propose and
  publish approved slices with parent and blocker links.

Reuse an existing issue for the same finding instead of filing a second one.
Read back the published body and labels, and record the verified issue URL against
the finding ID.

### Start work

For an agent implementation, identify the approved brief and confirm the ticket
is open, is not a parent spec, and has no open blockers. A `ready-for-agent` label
marks readiness, not an order to start. Use `/implement` when the maintainer asks
to start; use a single Hermes Kanban card instead when they explicitly ask for
background execution. Both use the GitHub brief as the reference.

For Kanban PR delivery, use the native review lane. Review the diff against the issue and
repository standards using the `code-review` skill; record the verdict and checks in the
card's run history. For security-sensitive changes, explicitly run
`hermes-security:security-diff-review` against the exact diff. Include the report or state
why the scan did not run. Route fixes back to the implementer rather than editing in review.

Hand off a reviewed draft PR linked to the issue. Use the `oxface/gloaming` completion
contract to verify the required `Repository integrity` check on the PR's current head.
For a `local-only` request, hand off the tested, uncommitted diff instead. The maintainer
approves and performs merges under the
[repository workflow](../conventions/repository.md).

## Pull requests as a triage surface

**PRs as a request surface: no.** Resolve a bare `#<number>` in triage as an issue.
An explicitly requested PR review follows the [repository workflow](../conventions/repository.md).

## Wayfinding operations

Wayfinding is not configured. Get separate maintainer approval before opening maps,
claiming decision tickets, or provisioning `wayfinder:*` labels. Use the parent and
dependency operations above for ordinary tickets.
