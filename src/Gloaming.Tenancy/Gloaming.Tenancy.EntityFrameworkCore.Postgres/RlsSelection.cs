namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

internal sealed record RlsSelection(string? Setting, IReadOnlyList<PolicyTarget> Targets);
