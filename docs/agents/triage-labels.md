# Triage labels

A triaged issue has one category (`bug` or `enhancement`) and exactly one state below.
Flag conflicting states to the maintainer before changing them. An open issue with no
triage state is eligible for intake even if it has other labels. Wayfinding maps and
decision tickets use their own labels and stay out of implementation triage.

| Skill role | GitHub label | Meaning |
| --- | --- | --- |
| `needs-triage` | `needs-triage` | A maintainer needs to evaluate the issue |
| `needs-info` | `needs-info` | Waiting for more information from the reporter |
| `ready-for-agent` | `ready-for-agent` | An agent can implement from a verified brief |
| `ready-for-human` | `ready-for-human` | The work requires human judgment or implementation |
| `wontfix` | `wontfix` | No work is planned |

Recommend dispositions to the maintainer before writing. When publishing an approved
spec or ticket as `ready-for-agent`, apply the appropriate category if known.
Readiness labels do not authorize dispatch or changes to Git or PR state; follow the
[repository workflow](../conventions/repository.md).
