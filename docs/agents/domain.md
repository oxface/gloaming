# Domain docs

Gloaming uses one repository glossary and one ADR directory for the engineering skills.
Use these paths for both reading and writing:

| Skill path | Gloaming equivalent |
| --- | --- |
| `GLOSSARY.md` | [Root `CONTEXT.md`](../../CONTEXT.md) |
| `GLOSSARY-MAP.md` | No separate map; start at [root `CONTEXT.md`](../../CONTEXT.md) |
| `docs/adr/` | [ADR index](../adr/README.md) and records alongside it |

Read the glossary, relevant ADRs, and owning contracts before recommending a change.
Use established terms in issues, proposals, and tests. Put resolved definitions in
`CONTEXT.md`; keep business rules and module Contracts with the consuming application.

Cite conflicting ADRs by number and explain why they should be revisited. Record accepted
architecture decisions in `docs/adr/` and link them from its index. Keep research and
proposals in ignored `docs/internal/`, per the [repository workflow](../conventions/repository.md).
