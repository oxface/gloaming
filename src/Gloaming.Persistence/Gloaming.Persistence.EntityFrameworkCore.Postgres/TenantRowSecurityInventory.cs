using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

/// <summary>Read-only deployment gate for tenant row security selected in a DbContext model.</summary>
public static class TenantRowSecurityInventory
{
    /// <summary>Connects with the restricted runtime login and certifies every table the context
    /// selects with <c>WithRls</c> or <c>WithRlsPolicy</c>: RLS enabled and forced, exactly the
    /// expected <c>gloaming_tenant</c> policy for its column, setting and type, and no other
    /// permissive policy. It also certifies that the login, directly or through role membership,
    /// has no <c>SUPERUSER</c>, <c>BYPASSRLS</c>, <c>CREATEROLE</c>, <c>REPLICATION</c> or server
    /// file or program role, and does not own the database, a selected table or that table's
    /// schema. The login must have no <c>CREATE</c> on selected schemas and see an empty setting
    /// baseline. Run it after migrations, at deployment or startup. Tables the model doesn't
    /// select are not checked.</summary>
    /// <returns>The verified tables, with restrictive policies reported for review.</returns>
    /// <exception cref="InvalidOperationException">The context selects no tables, or the deployment
    /// violates a rule; the message names each table or role and the rule it violates.</exception>
    public static async Task<IReadOnlyList<TenantRowSecurityTable>> VerifyAsync<TContext>(
        TContext context,
        string runtimeConnection,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeConnection);

        var targets = TenantRowSecurityExtensions.Targets(context.Model);
        if (targets.Count == 0)
            throw new InvalidOperationException(
                $"{typeof(TContext).Name} selects no tables for tenant row security."
            );

        var options = new NpgsqlConnectionStringBuilder(runtimeConnection);
        if (options.NoResetOnClose || options.Multiplexing)
            throw new InvalidOperationException(
                "Use reset-enabled, non-multiplexed Npgsql connections."
            );

        var violations = new List<string>();
        var verified = new List<TenantRowSecurityTable>();
        await using var connection = new NpgsqlConnection(runtimeConnection);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        string[] searchPath;
        await using (
            var command = new NpgsqlCommand(
                """
                SET TRANSACTION READ ONLY;
                SELECT pg_catalog.current_schemas(true)::pg_catalog.text[];
                SET LOCAL search_path = pg_catalog;
                """,
                connection,
                transaction
            )
        )
            searchPath = (string[])(await command.ExecuteScalarAsync(cancellationToken))!;

        // Resolve unqualified model tables in the original runtime search path. Deparse under
        // pg_catalog only so non-built-in policy functions/operators/collations stay qualified.
        string role = await VerifyRoleAsync(
            transaction,
            targets[0].Setting,
            violations,
            cancellationToken
        );
        foreach (var target in targets)
        {
            var table = await VerifyTableAsync(
                transaction,
                searchPath,
                role,
                target,
                violations,
                cancellationToken
            );
            if (table is not null)
                verified.Add(table);
        }

        if (violations.Count > 0)
            throw new InvalidOperationException(
                "PostgreSQL tenant row security verification failed:"
                    + string.Concat(violations.Distinct().Select(violation => "\n- " + violation))
            );

        return verified;
    }

    private static async Task<string> VerifyRoleAsync(
        NpgsqlTransaction transaction,
        string setting,
        List<string> violations,
        CancellationToken cancellationToken
    )
    {
        // MEMBER includes all direct and transitive grants, regardless of INHERIT and SET.
        // Superusers appear to be members of every role; report their own attributes instead.
        await using var command = new NpgsqlCommand(
            """
            SELECT current_user::text, session_user::text,
                NULLIF(current_setting(@setting, true), '') IS NOT NULL,
                d.datname::text, owner.rolname::text, r.oid = d.datdba,
                NOT r.rolsuper AND pg_has_role(r.oid, d.datdba, 'MEMBER'),
                ARRAY(
                    SELECT CASE WHEN g.oid = r.oid THEN privilege.reason
                        ELSE format('is a member of privileged role %I (%s)', g.rolname, privilege.reason)
                        END
                    FROM pg_roles g
                    CROSS JOIN LATERAL (VALUES
                        (g.rolsuper, 'is a superuser'),
                        (g.rolbypassrls, 'has BYPASSRLS'),
                        (g.rolcreaterole, 'has CREATEROLE'),
                        (g.rolreplication, 'has REPLICATION'),
                        (g.rolname IN ('pg_execute_server_program', 'pg_read_server_files',
                            'pg_write_server_files'), 'is a server file or program role')
                    ) AS privilege(enabled, reason)
                    WHERE privilege.enabled
                        AND (g.oid = r.oid OR (NOT r.rolsuper AND pg_has_role(r.oid, g.oid, 'MEMBER')))
                    ORDER BY g.rolname, privilege.reason
                )
            FROM pg_roles r
            JOIN pg_database d ON d.datname = current_database()
            JOIN pg_roles owner ON owner.oid = d.datdba
            WHERE r.rolname = current_user
            """,
            transaction.Connection,
            transaction
        );
        command.Parameters.AddWithValue("setting", setting);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException(
                "PostgreSQL tenant row security verification failed: runtime role or database owner not found."
            );

        string role = Identifier(reader.GetString(0));
        if (reader.GetString(1) != reader.GetString(0))
            violations.Add(
                $"role {role}: the session user {Identifier(reader.GetString(1))} switched to it; connect as the runtime login."
            );

        foreach (string reason in reader.GetFieldValue<string[]>(7))
            violations.Add($"role {role}: {reason}.");

        // Check ownership independently of the selected schemas. PostgreSQL makes the database
        // owner the implicit member of pg_database_owner, not a row in pg_auth_members.
        string database = Identifier(reader.GetString(3));
        if (reader.GetBoolean(5))
            violations.Add($"role {role}: owns database {database}.");
        else if (reader.GetBoolean(6))
            violations.Add(
                $"role {role}: is a member of the owner role {Identifier(reader.GetString(4))} of database {database}."
            );

        if (reader.GetBoolean(2))
            violations.Add($"role {role}: setting '{setting}' has a non-empty baseline.");

        return role;
    }

    private static async Task<TenantRowSecurityTable?> VerifyTableAsync(
        NpgsqlTransaction transaction,
        string[] searchPath,
        string role,
        TenantRowSecurityExtensions.PolicyTarget target,
        List<string> violations,
        CancellationToken cancellationToken
    )
    {
        string table =
            (target.Schema is null ? "" : Identifier(target.Schema) + ".")
            + Identifier(target.Table);
        string[] schemas = target.Schema is { } schema ? [schema] : searchPath;
        uint relation;
        await using (
            var command = new NpgsqlCommand(
                """
                SELECT c.oid, c.relrowsecurity, c.relforcerowsecurity,
                    pg_has_role(current_user, c.relowner, 'MEMBER'),
                    has_schema_privilege(current_user, n.oid, 'CREATE'), n.nspname::text,
                    c.relkind IN ('r', 'p'), format_type(a.atttypid, NULL),
                    CASE WHEN @uuid THEN a.atttypid = 'uuid'::regtype
                        ELSE a.atttypid IN ('text'::regtype, 'varchar'::regtype) END,
                    schema_owner.rolname::text, schema_owner.oid = r.oid,
                    NOT r.rolsuper AND pg_has_role(r.oid, schema_owner.oid, 'MEMBER')
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                JOIN pg_roles schema_owner ON schema_owner.oid = n.nspowner
                JOIN pg_roles r ON r.rolname = current_user
                LEFT JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0
                    AND NOT a.attisdropped AND a.attname = @column
                WHERE n.nspname::text = ANY(@schemas) AND c.relname = @table
                ORDER BY array_position(@schemas, n.nspname::text)
                LIMIT 1
                """,
                transaction.Connection,
                transaction
            )
        )
        {
            command.Parameters.AddWithValue("schemas", schemas);
            command.Parameters.AddWithValue("table", target.Table);
            command.Parameters.AddWithValue("column", target.Column);
            command.Parameters.AddWithValue("uuid", target.ColumnType == TenantColumnType.Uuid);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                violations.Add($"{table}: table not found.");
                return null;
            }

            string deployedSchema = Identifier(reader.GetString(5));
            table = deployedSchema + "." + Identifier(target.Table);
            if (!reader.GetBoolean(6))
            {
                violations.Add($"{table}: the resolved relation is not a table.");
                return null;
            }

            relation = reader.GetFieldValue<uint>(0);
            if (!reader.GetBoolean(1))
                violations.Add($"{table}: ROW LEVEL SECURITY is not enabled.");

            if (!reader.GetBoolean(2))
                violations.Add($"{table}: FORCE ROW LEVEL SECURITY is not set.");

            if (reader.GetBoolean(3))
                violations.Add(
                    $"{table}: runtime role {role} owns it or is a member of its owner."
                );

            // A schema owner can grant itself CREATE again and drop or rename objects in the
            // schema, so ownership fails whatever CREATE it currently holds. Superusers appear
            // to be members of every role; their own attribute is reported instead.
            if (reader.GetBoolean(10))
                violations.Add($"role {role}: owns schema {deployedSchema}.");
            else if (reader.GetBoolean(11))
                violations.Add(
                    $"role {role}: is a member of the owner role {Identifier(reader.GetString(9))} of schema {deployedSchema}."
                );

            if (reader.GetBoolean(4))
                violations.Add($"role {role}: has CREATE on schema {deployedSchema}.");

            if (reader.IsDBNull(8))
                violations.Add($"{table}: policy column {Identifier(target.Column)} is missing.");
            else if (!reader.GetBoolean(8))
                violations.Add(
                    $"{table}: policy column {Identifier(target.Column)} has unexpected type {reader.GetString(7)}; expected {ColumnTypes(target.ColumnType)}."
                );
        }

        var restrictive = new List<string>();
        bool found = false;
        await using (
            var command = new NpgsqlCommand(
                """
                SELECT p.polname::text, p.polcmd = '*' AND p.polpermissive AND p.polroles = ARRAY[0::oid],
                    p.polpermissive, pg_get_expr(p.polqual, p.polrelid),
                    pg_get_expr(p.polwithcheck, p.polrelid),
                    EXISTS (SELECT 1 FROM pg_depend d
                        WHERE d.classid = 'pg_policy'::regclass AND d.objid = p.oid
                            AND d.refclassid = 'pg_operator'::regclass
                            AND d.refobjid NOT IN ('=(text,text)'::regoperator, '=(uuid,uuid)'::regoperator))
                FROM pg_policy p WHERE p.polrelid = @relation ORDER BY p.polname
                """,
                transaction.Connection,
                transaction
            )
        )
        {
            command.Parameters.Add(
                new NpgsqlParameter("relation", NpgsqlDbType.Oid) { Value = relation }
            );
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                string name = reader.GetString(0);
                if (name != TenantRowSecurityExtensions.Policy)
                {
                    if (reader.GetBoolean(2))
                        violations.Add(
                            $"{table}: extra permissive policy {Identifier(name)} widens access."
                        );
                    else
                        restrictive.Add(name);

                    continue;
                }

                found = true;
                if (!reader.GetBoolean(1))
                    violations.Add($"{table}: policy {name} must be permissive FOR ALL TO PUBLIC.");

                // The deparser prints NULLIF(args), not the identity of its bound equality
                // operator. Supplement the visible expression check with catalog dependencies.
                if (reader.GetBoolean(5))
                    violations.Add($"{table}: policy {name} depends on an unexpected operator.");

                string expected = TenantRowSecurityExtensions.Predicate(
                    target.Column,
                    target.Setting,
                    target.ColumnType
                );
                string shape =
                    $"the {target.ColumnType.ToString().ToLowerInvariant()} predicate on column {Identifier(target.Column)} for setting '{target.Setting}'";
                foreach (var (clause, ordinal) in new[] { ("USING", 3), ("WITH CHECK", 4) })
                {
                    string? deployed = reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
                    if (!PolicyExpression.Matches(deployed, expected))
                        violations.Add(
                            $"{table}: policy {name} {clause} {deployed ?? "(none)"} is not {shape}."
                        );
                }
            }
        }

        if (!found)
            violations.Add($"{table}: policy {TenantRowSecurityExtensions.Policy} is missing.");

        return new(table, target.Column, target.Setting, target.ColumnType, restrictive);
    }

    private static string ColumnTypes(TenantColumnType type) =>
        type == TenantColumnType.Uuid ? "uuid" : "text or character varying";

    // PostgreSQL's quoting for messages: bare when the name needs no quotes.
    private static string Identifier(string name) =>
        name.Length > 0
        && (char.IsAsciiLetterLower(name[0]) || name[0] == '_')
        && name.All(character =>
            char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '_'
        )
            ? name
            : "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
