namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

// The names of tenant row security's two policies, and the statements that enable row security
// and create and drop the policies. TenantRlsMetadata validated the setting and role names of a
// PolicyTarget. Nothing here checks them again, and quoting alone would let the role "public" in.
internal static class RlsPolicySql
{
    internal const string Policy = "gloaming_tenant";
    internal const string ExemptPolicy = "gloaming_tenant_exempt";

    private static string EnableSql(
        string target,
        string predicate,
        IReadOnlyCollection<string> exemptRoles
    )
    {
        string sql = $"""
            ALTER TABLE {target} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {target} FORCE ROW LEVEL SECURITY;
            {CreatePolicy(target, predicate)}
            """;
        return exemptRoles.Count == 0
            ? sql
            : $"{sql}\n{CreateExemptPolicy(target, Roles(exemptRoles))}";
    }

    // Drops the reserved policies before creating them again, so a repeated run leaves the same
    // catalog state.
    internal static string ApplySql(PolicyTarget target)
    {
        string table =
            (target.Schema is null ? "" : RlsCommands.Quote(target.Schema) + ".")
            + RlsCommands.Quote(target.Table);
        string predicate = Predicate(target.Column, target.Setting, target.ColumnType);
        return $"{DropPolicySql(table)}\n{EnableSql(table, predicate, target.ExemptRoles)}";
    }

    // Drops both reserved policies if they exist, whatever roles the exempt one names.
    private static string DropPolicySql(string target) => $"""
        DROP POLICY IF EXISTS {ExemptPolicy} ON {target};
        DROP POLICY IF EXISTS {Policy} ON {target};
        """;

    // The deployed statement. The verifier also creates it on a temporary probe table, so that
    // PostgreSQL deparses the expected policy the same way it deparses the deployed one.
    internal static string CreatePolicy(string target, string predicate) => $"""
        CREATE POLICY {Policy} ON {target} FOR ALL TO PUBLIC
            USING ({predicate}) WITH CHECK ({predicate});
        """;

    // The lane's policy. Permissive policies combine with OR, so a session holding one of these
    // roles' privileges sees and writes every row, and every other session keeps gloaming_tenant
    // only. `roles` is a quoted role list; the verifier's probe passes PUBLIC because the role
    // list doesn't affect how PostgreSQL deparses the clauses.
    internal static string CreateExemptPolicy(string target, string roles) => $"""
        CREATE POLICY {ExemptPolicy} ON {target} FOR ALL TO {roles}
            USING (true) WITH CHECK (true);
        """;

    private static string Roles(IEnumerable<string> roles) =>
        string.Join(", ", roles.Select(RlsCommands.Quote));

    // Both policy clauses use this predicate. The setting name is validated and the column is
    // quoted, so the text is safe to embed in DDL.
    internal static string Predicate(string tenantColumn, string settingName, TenantColumnType type)
    {
        string column = RlsCommands.Quote(tenantColumn);
        string current = $"NULLIF(current_setting('{settingName}', true), '')";
        return type switch
        {
            TenantColumnType.Text => $"{column} COLLATE \"C\" = {current}",
            // PostgreSQL rejects COLLATE on uuid; casting the setting keeps the column's index usable.
            TenantColumnType.Uuid => $"{column} = {current}::uuid",
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
    }
}
