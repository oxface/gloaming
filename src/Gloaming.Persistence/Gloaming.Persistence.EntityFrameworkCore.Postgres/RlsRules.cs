namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

// The deployed-policy verifier's rules, a pure function of the facts it read. The order of the
// faults is the order in which they are reported: the login's, then each table's catalog faults,
// then each table's policy predicates.
internal static class RlsRules
{
    internal static (
        IReadOnlyList<string> Violations,
        IReadOnlyList<TenantRowSecurityTable> Verified
    ) Apply(RlsFacts facts)
    {
        var violations = new List<string>();
        var verified = new List<TenantRowSecurityTable>();
        string role = RlsCommands.Name(facts.Runtime.CurrentUser);
        ApplyLoginRules(facts.Runtime, role, violations);
        foreach (var table in facts.Tables)
            if (ApplyTableRules(table, role, violations) is { } checkedTable)
                verified.Add(checkedTable);

        foreach (var table in facts.Tables)
            ComparePredicates(table, violations);

        return ([.. violations.Distinct()], verified);
    }

    // The deployed policy whose predicate can be compared with PostgreSQL's rendering of the
    // expected one: that needs a column of a supported type to copy. Null otherwise.
    internal static RlsFacts.Policy? ComparablePolicy(RlsFacts.Table table) =>
        table.Relation is { IsTable: true, IsInHierarchy: false, Column: { } column } relation
        && IsSupported(column)
            ? relation.Policies.FirstOrDefault(policy =>
                policy.Name == TenantRowSecurityExtensions.Policy
            )
            : null;

    // Only a table whose model declares exempt roles may carry the lane's policy; anywhere else
    // it is just another permissive policy that widens access.
    internal static RlsFacts.Policy? ExemptPolicy(RlsFacts.Table table) =>
        table.Target.ExemptRoles.Count > 0
            ? table.Relation?.Policies.FirstOrDefault(policy =>
                policy.Name == TenantRowSecurityExtensions.ExemptPolicy
            )
            : null;

    private static void ApplyLoginRules(RlsFacts.Login login, string role, List<string> violations)
    {
        if (login.AuthenticatedUser != login.CurrentUser)
            violations.Add(
                $"role {role}: the session authenticated as {RlsCommands.Name(login.AuthenticatedUser)} and switched to it; remove the SET ROLE or SET SESSION AUTHORIZATION, or reset the pooled connection."
            );

        foreach (string reason in login.PrivilegedReasons)
            violations.Add($"role {role}: {reason}.");

        foreach (string reason in login.ExemptReasons)
            violations.Add($"role {role}: {reason}.");

        // Check ownership independently of the selected schemas. PostgreSQL makes the database
        // owner the implicit member of pg_database_owner, not a row in pg_auth_members.
        string database = RlsCommands.Name(login.Database);
        if (login.OwnsDatabase)
            violations.Add($"role {role}: owns database {database}.");
        else if (login.IsMemberOfDatabaseOwner)
            violations.Add(
                $"role {role}: is a member of the owner role {RlsCommands.Name(login.DatabaseOwner)} of database {database}."
            );

        if (login.HasSettingBaseline)
            violations.Add($"role {role}: setting '{login.Setting}' has a non-empty baseline.");
    }

    // Returns the table as verification reports it, or null when the relation can't be checked.
    private static TenantRowSecurityTable? ApplyTableRules(
        RlsFacts.Table facts,
        string role,
        List<string> violations
    )
    {
        var target = facts.Target;
        string table = TableName(target, facts.Relation);
        if (facts.Relation is not { } relation)
        {
            violations.Add($"{table}: table not found.");
            return null;
        }

        if (!relation.IsTable)
        {
            violations.Add($"{table}: the resolved relation is not a table.");
            return null;
        }

        // A query that names a partition or an inheritance parent or child applies only
        // that relation's own policies, so rows of the selected table could be read without
        // its policy. Only ordinary tables outside any such tree are supported.
        if (relation.IsInHierarchy)
        {
            violations.Add(
                $"{table}: partitioned tables, partitions and inheritance parents or children are unsupported for tenant row security."
            );
            return null;
        }

        if (!relation.IsRlsEnabled)
            violations.Add($"{table}: ROW LEVEL SECURITY is not enabled.");

        if (!relation.IsRlsForced)
            violations.Add($"{table}: FORCE ROW LEVEL SECURITY is not set.");

        if (relation.IsOwnedByLogin)
            violations.Add($"{table}: runtime role {role} owns it or is a member of its owner.");

        // Row security doesn't limit TRUNCATE, creating triggers or foreign-key checks. Like
        // the role attributes, a privilege held through any membership or PUBLIC counts.
        if (relation.UngovernedPrivileges.Count > 0)
            violations.Add(
                $"{table}: runtime role {role} holds {string.Join(", ", relation.UngovernedPrivileges)}, which row security does not govern."
            );

        // A schema owner can grant itself CREATE again and drop or rename objects in the
        // schema, so ownership fails whatever CREATE it currently holds. Superusers appear
        // to be members of every role; their own attribute is reported instead.
        string schema = RlsCommands.Name(relation.Schema);
        if (relation.OwnsSchema)
            violations.Add($"role {role}: owns schema {schema}.");
        else if (relation.IsMemberOfSchemaOwner)
            violations.Add(
                $"role {role}: is a member of the owner role {RlsCommands.Name(relation.SchemaOwner)} of schema {schema}."
            );

        if (relation.HasCreateOnSchema)
            violations.Add($"role {role}: has CREATE on schema {schema}.");

        if (relation.Column is not { } column)
            violations.Add($"{table}: policy column {RlsCommands.Name(target.Column)} is missing.");
        else if (!IsSupported(column))
            violations.Add(
                $"{table}: policy column {RlsCommands.Name(target.Column)} has unexpected type {column.Type}; expected {ColumnTypes(target.ColumnType)}."
            );

        return ApplyPolicyRules(facts, relation, table, violations);
    }

    private static TenantRowSecurityTable ApplyPolicyRules(
        RlsFacts.Table facts,
        RlsFacts.Relation relation,
        string table,
        List<string> violations
    )
    {
        var target = facts.Target;
        var exempt = ExemptPolicy(facts);
        var restrictive = new List<string>();
        string[] exemptRoles = [];
        bool found = false;
        foreach (var policy in relation.Policies)
        {
            string name = policy.Name;
            if (policy == exempt)
            {
                exemptRoles = [.. policy.Roles.Order(StringComparer.Ordinal)];
                if (!policy.IsPermissiveForAll || !exemptRoles.SequenceEqual(target.ExemptRoles))
                    violations.Add(
                        $"{table}: policy {name} must be permissive FOR ALL TO {string.Join(", ", target.ExemptRoles.Select(RlsCommands.Name))}; it is for {string.Join(", ", exemptRoles.Select(role => role == "PUBLIC" ? role : RlsCommands.Name(role)))}."
                    );

                if (policy.HasUnexpectedOperator)
                    violations.Add($"{table}: policy {name} depends on an unexpected operator.");

                continue;
            }

            if (name != TenantRowSecurityExtensions.Policy)
            {
                if (policy.IsPermissive)
                    violations.Add(
                        $"{table}: extra permissive policy {RlsCommands.Name(name)} widens access."
                    );
                else
                    restrictive.Add(name);

                continue;
            }

            found = true;
            if (!policy.IsPermissiveForAllToPublic)
                violations.Add($"{table}: policy {name} must be permissive FOR ALL TO PUBLIC.");

            // The deparser prints NULLIF(args), not the identity of its bound equality
            // operator. Supplement the visible expression check with catalog dependencies.
            if (policy.HasUnexpectedOperator)
                violations.Add($"{table}: policy {name} depends on an unexpected operator.");
        }

        if (!found)
            violations.Add($"{table}: policy {TenantRowSecurityExtensions.Policy} is missing.");

        if (target.ExemptRoles.Count > 0 && exempt is null)
            violations.Add(
                $"{table}: policy {TenantRowSecurityExtensions.ExemptPolicy} is missing."
            );

        return new(table, target.Column, target.Setting, restrictive, exemptRoles);
    }

    private static void ComparePredicates(RlsFacts.Table facts, List<string> violations)
    {
        if (ComparablePolicy(facts) is not { } deployed)
            return;

        var target = facts.Target;
        string table = TableName(target, facts.Relation);
        string expected = facts.Expected?.Predicate
            ?? throw new InvalidOperationException(
                $"PostgreSQL tenant row security verification failed: the probe for {table} returned no policy."
            );
        Compare(
            TenantRowSecurityExtensions.Policy,
            deployed,
            expected,
            $"the {target.ColumnType.ToString().ToLowerInvariant()} predicate on column {RlsCommands.Name(target.Column)} for setting '{target.Setting}'"
        );

        if (ExemptPolicy(facts) is not { } exempt)
            return;

        string unconditional = facts.Expected.Exempt
            ?? throw new InvalidOperationException(
                $"PostgreSQL tenant row security verification failed: the probe for {table} returned no exempt policy."
            );
        Compare(
            TenantRowSecurityExtensions.ExemptPolicy,
            exempt,
            unconditional,
            "the unconditional exempt clause"
        );

        void Compare(string name, RlsFacts.Policy policy, string rendered, string shape)
        {
            foreach (
                var (clause, text) in new[]
                {
                    ("USING", policy.Using),
                    ("WITH CHECK", policy.WithCheck),
                }
            )
                if (!string.Equals(text, rendered, StringComparison.Ordinal))
                    violations.Add(
                        $"{table}: policy {name} {clause} {text ?? "(none)"} is not {shape}."
                    );
        }
    }

    // The deployed schema once PostgreSQL resolved the relation, else the model's, if it has one.
    private static string TableName(
        TenantRowSecurityExtensions.PolicyTarget target,
        RlsFacts.Relation? relation
    )
    {
        string? schema = relation?.Schema ?? target.Schema;
        return (schema is null ? "" : RlsCommands.Name(schema) + ".")
            + RlsCommands.Name(target.Table);
    }

    // The type the model declares, in a form the probe can copy: format_type's rendering with its
    // modifier. Only these reach the probe's DDL.
    private static bool IsSupported(RlsFacts.Column column) =>
        column.HasExpectedType
        && (
            column.DeclaredType is "text" or "uuid" or "character varying"
            || (
                column.DeclaredType.StartsWith("character varying(", StringComparison.Ordinal)
                && column.DeclaredType.EndsWith(')')
                && column.DeclaredType.Length > "character varying()".Length
                && column.DeclaredType["character varying(".Length..^1].All(char.IsAsciiDigit)
            )
        );

    private static string ColumnTypes(TenantColumnType type) =>
        type == TenantColumnType.Uuid ? "uuid" : "text or character varying";
}
