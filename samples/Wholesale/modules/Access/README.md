# Access module

Access owns the sample's application users, exact external identity links (issuer and
subject), Organizations and memberships. Its tables live in the global `access` schema, so
identity and membership queries run before a tenant is selected. The Gloaming actor identity
and tenancy libraries do not depend on Access.

`IApplicationAccess` resolves a user from an exact external identity, a public Organization from
its slug, and a member Organization for a user with an Active membership. The
[API](../../Api/README.md) uses these to admit each protected request.

## Why Access is application code

The actor and tenancy libraries grant no authorization, and a user can belong to several
Organizations, so the sample resolves identities and admits an Organization before any tenant
context exists. Access is therefore consumer code with its own schema, `DbContext` and native
migrations, and no current-tenant filter: a filter would need an artificial scope or a bypass,
and memberships cached in a cookie would delay revocation. One consumer does not justify a
reusable Access library; neither the actor and tenancy cores nor their HTTP adapters reference
Access, EF or each other.

- An external issuer and subject pair resolves exactly to one global application user. Mapping
  creates no user, links nothing by email and updates no profile. The API maps the domain
  identities into the technical actor and tenant keys explicitly.
- Protected admission reads the selected Organization and an Active membership afresh, in one
  statement, before publishing tenancy. A committed revocation blocks the next admission; an
  already admitted operation keeps its immutable context, and an admission concurrent with
  revocation may see the earlier state. Admission does not keep authorization current through
  a later business transaction.
- At most one current Active or Suspended membership exists per user and Organization; removed
  memberships may remain beside it. Statuses are stored as 1, 2 and 3, and undefined values are
  rejected.
- The public catalog is an explicit endpoint exception, available to anonymous callers and to
  authenticated non-members. Native `AllowAnonymous` only selects the authentication policy.
  An unknown and an inaccessible Organization get the same response, and an unmapped
  authenticated principal is still rejected on public endpoints.
- Access reads use request-scoped native persistence and propagate cancellation and database
  faults. The schema is a consumer registry, not unrestricted access to tenant business data.
- Hosts run setup explicitly: startup never migrates, seeds, saves or retries requests.
  Invitations, roles and resource permissions are application policy.

## Admitted Organizations

`AdmittedOrganizations` in Access.Contracts is the deployment's set of exact Organization IDs
admitted to workflow messages, workflow scheduling and the Worker's workflow operator roles.
Sales and Inventory refuse any other Organization on those paths, and the stock-issue deadline
worker scans each admitted Organization. The set grants no membership: human operations still
pass membership admission.

The Worker binds the set from the `AdmittedOrganizations` configuration array through
[`AdmittedOrganizationsConfiguration`](../../Worker/AdmittedOrganizationsConfiguration.cs).
An empty set, a blank ID, surrounding whitespace or a repeated ID is refused. Comparison is
ordinal, so an ID with different casing is not admitted. Workflow operator roles select one
admitted Organization with the `Organization` setting or, where the role allows it, use the
first configured one. The separate `inventory` maintenance role takes an explicit
`Organization`; it does not use this set.

```sh
AdmittedOrganizations__0=wholesale-alpha
AdmittedOrganizations__1=wholesale-beta
```

## Membership administration

`IMembershipAdministration` reads one membership by ID and suspends or reactivates it. The
caller establishes a human actor and the selected Organization. Every call rechecks that the
caller has an Active membership with the `CanAdministerMemberships` grant in that Organization.
That grant applies only to this capability. There is no member listing or grant editor.

```csharp
services.AddAccessDatabase(connection);
services.AddAccessQueries();
services.AddMembershipAdministration();

// Inside one admitted human operation scope:
var observed = await administration.ReadAsync(membershipId, cancellationToken);
var outcome = await administration.SuspendAsync(
    new MembershipChange(membershipId, observed!.Revision), cancellationToken);
```

The sample's policies: an administrator cannot suspend themselves, the last active
administrator cannot be suspended, only Suspended memberships can be reactivated, and grants
are kept during suspension.

| Result | Meaning |
| --- | --- |
| Changed | The status changed, the revision increased by one and an audit entry was written. |
| AlreadyInRequestedState | The revision matches and the status already matches. Nothing is written. |
| Conflict | The expected revision is stale, or a concurrent write won. Read again in a fresh scope. |
| NotFound | The target is missing or in another Organization, or the caller lacks authority. These cases are not distinguished. |
| InvalidTransition | The membership is Removed. |
| SelfSuspensionNotAllowed / LastAdministrator | A safeguard refused the change. LastAdministrator is checked first. |

Each change runs in its own ReadCommitted transaction, which the command begins, saves and
commits; use a fresh scope per call. The command locks the Organization row before reading
authority and target state, so two administrators cannot suspend each other concurrently. An
accepted change stages its audit entry through
[Gloaming.Auditing](../../../../src/Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md)
in the same transaction. A retry with the old revision after a success returns Conflict; after a
lost commit response, read again to see the current state. A database serialization failure
(`40001`) or deadlock (`40P01`) is not a Conflict: it rolls back and escapes as an exception, and
retrying it is the host's choice.

Suspension refuses the next admission to that Organization only; the user's identity link and
other memberships remain. Reactivation updates the same membership row.

The [HTTP endpoints](../../Api/README.md#membership-administration) expose the read, suspend and
reactivate operations. The demo seed grants Alpha administration in North (`wholesale-alpha`)
and Beta administration in South (`wholesale-beta`); Alpha also has a plain South membership.
[Membership proofs](../../IntegrationTests/Api/MembershipTests.cs) and
[transaction proofs](../../IntegrationTests/Api/MembershipTests.Transactions.cs) cover these
outcomes.
