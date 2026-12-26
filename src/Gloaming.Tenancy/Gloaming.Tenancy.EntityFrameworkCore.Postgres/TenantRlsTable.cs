namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

/// <summary>A selected table whose deployed row security matched the context's model.</summary>
/// <param name="Table">The schema-qualified name of the table checked in PostgreSQL.</param>
/// <param name="Column">The policy column.</param>
/// <param name="Setting">The tenant setting that the policy compares.</param>
/// <param name="RestrictivePolicies">The other restrictive policies on the table, reported for
/// review.</param>
/// <param name="ExemptRoles">The roles of the table's deployed exempt policy, in ordinal
/// order.</param>
/// <remarks>Restrictive policies only narrow access, so they do not fail verification. The exempt
/// roles are those of the <c>gloaming_tenant_exempt</c> policy, which matched the roles the model
/// declares; sessions holding their privileges read and write every row. The list is empty when the
/// model declares none.</remarks>
public sealed record TenantRlsTable(
    string Table,
    string Column,
    string Setting,
    IReadOnlyList<string> RestrictivePolicies,
    IReadOnlyList<string> ExemptRoles
);
