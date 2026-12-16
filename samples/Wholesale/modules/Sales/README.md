# Sales module

Sales owns customer profiles, private draft orders, customer order allowances, stock-issue
requests and compensating stock reservations. Its tables live in the tenant-owned `sales`
schema. Hosts register each capability explicitly and apply the module's migrations in their
setup modes.

| Registration | Capability | Gloaming library |
| --- | --- | --- |
| `AddSalesDatabase`, `AddSalesHttpDatabase`, `AddSalesOperatorDatabase` | Sales context, tenant ownership and save validation; the last two add [row security](#row-security) | [Persistence](../../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore/README.md) |
| `AddCustomerProfiles` | Versioned profile edits with an audit entry | [Auditing](../../../../src/Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md) |
| `AddDraftOrderQueries`, `AddDraftOrderCommands` | Private drafts and submission with an allowance reaction | [Event reactions](../../../../src/Gloaming.EventReactions/Gloaming.EventReactions.EntityFrameworkCore/README.md), [command receipts](command-receipts.md) |
| `AddStockIssueRequests`, `AddStockReservationOrders` | Durable stock-issue requests and the compensating reservation workflow with Inventory | [Inbox](../../../../src/Gloaming.Messaging/docs/inbox.md), [workflows](../../../../src/Gloaming.Messaging/docs/workflows.md), [command receipts](command-receipts.md) |

## Customer profiles

`ICustomerProfiles.ChangeAsync` replaces a customer's display name and address line as one
versioned edit. It requires a human actor. The service begins its own transaction and commits
the profile change with its audit entry. A stale version returns Conflict and leaves the
accepted profile unchanged. A database serialization failure (`40001`) or deadlock (`40P01`) is
not a Conflict and escapes as an exception, here and in draft saves: `DatabaseFaults` recognizes
both, and `DraftOrderFailures.IsVersionConflict` returns false for them.

## Private drafts

Sales grants Read or Edit on one draft to a human or system actor; Edit includes Read. Queries
and existing-draft commands require an identified actor and a selected Organization, and they
filter by grant before loading details, counts, totals and pages. A missing draft and an
inaccessible draft both return NotFound. The grant table's foreign key includes the Organization,
so a grant cannot point at another Organization's draft. Sales has no grant administration API;
`DraftOrderAccessDemoSeed` stages the demo grants.

Draft commands require a human actor and a Sales transaction that the caller began. Creating a
draft also stages an Edit grant for its creator. `Changed` is a proposal until the caller saves
and commits. Submission raises `DraftSubmitted`, and the `ReserveCustomerAllowance` reaction
reserves the customer's allowance when the caller saves. A missing or exceeded allowance fails
the save; rolling back leaves the draft unsubmitted.

`IDraftOrderAuthorization.IsAllowedAsync` lets a host check a permission itself; the API's
draft authorization handler uses it. The query and command entry points still check grants.
Actor and Organization come from the established operation context, never from arguments.

## Row security

`AddSalesHttpDatabase(connection)` selects PostgreSQL row security for eight tables: customer
profiles and addresses, drafts, draft lines, draft grants, order allowances, audit entries and
command receipts. Every EF command, including queries, then needs a transaction that the caller
began. The [API](../../Api/README.md#restricted-logins-and-sales-row-security) uses it with its
restricted Sales login. The Worker's one-Organization operator roles call
`AddSalesOperatorDatabase(connection)`: the same model registered with
`RlsScope.TransactionOrConnection`, so connections EF opens for reads outside a transaction also
carry the Organization. `AddSalesDatabase` without row security remains for trusted hosts that rely
on EF filters and save validation: the workers' finite setup on the table owner's connection,
their cross-Organization `run` role on its [restricted login](../../Worker/WorkerLogins.cs), and
the scenario proofs.

`AddSalesReservationReplyDatabase` selects row security on the workflow and inbox tables
instead. The [reservation reply processor](../../Worker/Broker/sales-inbox-rls.md) uses it with
`AddAdmittedStockReservationReplies`: the host establishes the Organization and system actor
before the worker's processing delegate begins the step's transaction through the context, and
the handler checks that context.

`SalesRowSecurityPolicies` deploys and checks each set, using the `TenantSetting` setting.
`ApplyHttpAsync` and `ApplyReplyAsync` run the library's
[`ApplyAsync`](../../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#deploy-policies-apply-then-verify)
as the Sales table owner after the ordinary migrations. `ApplyReplyAsync` also applies the reply
deployment's outbox policies from their own
[migration](Sales/RowSecurity/ReplyPolicies/20261211033837_EnableReplyPolicies.cs) and history
table; the ordinary Sales migrations contain no policies. `VerifyHttpAsync` and
`VerifyReplyAsync` run the library verifier against the matching model and also fail on any
restrictive policy. Because the assembly has two migration contexts, pass
`--context SalesDbContext` to `dotnet ef` for the ordinary Sales migrations.

## Executable usage and evidence

- [HTTP draft permissions](../../Api/README.md#private-draft-permissions) composes admission,
  late resource checks, queries and antiforgery-protected versioned edits.
- The [CQRS scenario](../../IntegrationTests/Scenarios/Cqrs/README.md) exercises permitted
  selection and snapshot timing.
- [HTTP RLS proofs](../../IntegrationTests/Api/RowSecurityTests.cs) exercise the restricted role
  through `UseRls`, including receipt replay.
