namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

/// <summary>A selected table whose deployed row security matched the context's model.</summary>
/// <param name="Table">The schema-qualified name of the table checked in PostgreSQL.</param>
/// <param name="Column">The policy column.</param>
/// <param name="Setting">The tenant setting the policy compares.</param>
/// <param name="ColumnType">The policy shape the column type selects.</param>
/// <param name="RestrictivePolicies">Other restrictive policies on the table. They only narrow
/// access, so they are reported for review rather than failing verification.</param>
/// <param name="ExemptRoles">The roles of the table's deployed <c>gloaming_tenant_exempt</c>
/// policy, in ordinal order, which matched the roles the model declares. Sessions holding their
/// privileges read and write every row. Empty when the model declares none.</param>
public sealed record TenantRowSecurityTable(
    string Table,
    string Column,
    string Setting,
    TenantColumnType ColumnType,
    IReadOnlyList<string> RestrictivePolicies,
    IReadOnlyList<string> ExemptRoles
);
