namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

// One selected table of a completed model, as the deployed-policy verifier expects it.
// ExemptRoles are distinct and in ordinal order.
internal sealed record PolicyTarget(
    string? Schema,
    string Table,
    string Column,
    string Setting,
    TenantColumnType ColumnType,
    IReadOnlyList<string> ExemptRoles,
    string Entity
);
