using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

// SavedKeys holds the policy property of each entity that a save compares with the tenant.
internal sealed record RlsSelection(
    string? Setting,
    IReadOnlyList<PolicyTarget> Targets,
    IReadOnlyDictionary<IEntityType, IProperty> SavedKeys
);
