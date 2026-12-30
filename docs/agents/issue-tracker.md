# Work intake and delivery

[Issue process](issue-process.md) says how an issue moves from a report to a merged change, what
each label means and who sets it. This page holds what is particular to `oxface/gloaming`.

GitHub Issues hold reports, reporter conversations and the work that is agreed or proposed, as
long as it can be public; the maintainer keeps the rest. On the maintainer's machine, an Orca
workspace holds the ownership and progress of one active change. Repository docs hold durable
decisions and contracts. Reporting an issue or contributing needs neither Orca nor an agent.

## Assess intake

- **Report:** Check the owning contract and existing issues or pull requests, and verify the
  claim where possible. Keep reporter communication in the issue. Issue forms apply
  `needs-triage` and the matching category, `bug` or `enhancement`. Follow the
  [contribution guide](../../CONTRIBUTING.md) for proposals and outside patches. Pull requests
  are delivery and review, not intake.
- **Request from a consuming application:** Follow
  [the issue process](issue-process.md#requests-from-a-consuming-application-to-a-library). State
  the need so that it reads naturally in the [Wholesale sample](../../samples/Wholesale/), the
  neutral consumer in this repository.
- **Research finding:** Report `ID · suggested decision`, the reason it matters, the evidence
  location, and any decision needed. Report incomplete coverage; successful no-change runs stay
  silent. Verify ownership and the gap against the contract and tests before proposing work.
  Scheduled research does not publish or start work; the maintainer picks what becomes an issue.
  Keep private evidence out of the issue.
- **Maintainer request:** Clarify unresolved choices and record settled decisions in the
  [domain docs' owning locations](domain.md).

## Briefs

Before 1.0, prefer the clean break: no compatibility layer and no deprecation period. A brief says
whether the change is breaking by [the pre-1.0 rule](../compatibility.md#pre-10-versions), which
can count an added overload or optional parameter as breaking. Features and breaking changes move
the minor version; only a compatible fix ships in a patch.

Include agreed test seams when relevant. If the work needs splitting, propose independently
verifiable changes and name only prerequisites that genuinely block one.

## Run work

Use one workspace per reviewable change. Check for an existing workspace, branch or pull request
before starting a second one, re-read the live issue, and confirm that it is open, is not a parent
brief and has no open *blocked by* issue. Work that depends on an unmerged pull request waits for the merge; do not stack pull
requests. If work needs a decision or capability, say in its chat what is blocking it.

## Review and deliver

Deliver in the [steps in AGENTS.md](../../AGENTS.md#delivery). Review the exact diff
against the brief and repository standards. Record the verdict, checks that ran, and any
gaps. For security-sensitive changes, run a dedicated security diff review on the exact
candidate. The pull request says only whether it ran; findings go to the maintainer in the
chat, as the [issue process](issue-process.md#security) says. Send fixes back to the implementer,
then verify the revised candidate.

Hand over the pull request as a [review package](owner-collaboration.md#review-package) and
link the source issue if there is one. A change is done when the maintainer has merged it.

## Tool mappings

**GitHub:** Pass `--repo oxface/gloaming` to GitHub CLI commands. Read back changes to the public
issue or pull request after writing. A failed dependency lookup is not proof of no blockers.

**Orca:** The Workspace Board shows every active change by status. Set a workspace to In
review when it waits for the maintainer.
