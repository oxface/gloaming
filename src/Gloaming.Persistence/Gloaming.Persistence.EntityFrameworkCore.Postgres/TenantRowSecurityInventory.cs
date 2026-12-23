using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

/// <summary>Deployment of tenant row security selected in a DbContext model: apply the policies
/// with the migration authority, then verify them with the restricted runtime login and each
/// tenantless lane's login.</summary>
public static class TenantRowSecurityInventory
{
    /// <summary>Deploys row security for every table the context selects with <c>WithRls</c> or
    /// <c>WithRlsPolicy</c>, from the context's current model. For each table it drops the
    /// reserved <c>gloaming_tenant</c> and <c>gloaming_tenant_exempt</c> policies if they exist,
    /// enables and forces RLS, and creates <c>gloaming_tenant</c> for the policy column, setting
    /// and column type, and <c>gloaming_tenant_exempt</c> where the model declares exempt roles.
    /// Running it again leaves the same policies. It does not touch tables the model doesn't
    /// select, other policies or grants. A context that selects no tables changes nothing; the
    /// verifier refuses it.
    /// <para>Run it on a context connected as the migration authority, after the migrations are
    /// applied and before <see cref="VerifyAsync"/>. It runs in the context's current
    /// transaction, or otherwise in one transaction of its own through the context's execution
    /// strategy, so either every selected table gets its policies or none changes. A caller that
    /// supplies the transaction commits it before <see cref="VerifyAsync"/>, which connects
    /// separately, and rolls it back or disposes it on failure or cancellation; a transaction of
    /// its own is committed before the method returns. Each
    /// statement locks its table exclusively until that transaction ends. The statements take the
    /// connection string's <c>Command Timeout</c>, not EF's command timeout. The tables, policy
    /// columns and exempt roles must exist.</para></summary>
    /// <exception cref="PostgresException">PostgreSQL refused a statement, for example because a
    /// table, column or exempt role doesn't exist or the login doesn't own a table.</exception>
    /// <exception cref="InvalidOperationException">The context's connection is not an Npgsql
    /// connection, or the transaction it runs in is not an Npgsql transaction.</exception>
    public static async Task ApplyAsync<TContext>(
        TContext context,
        CancellationToken cancellationToken
    )
        where TContext : DbContext
    {
        string sql = GenerateApplyScript(context);
        if (sql.Length == 0)
            return;

        var database = context.Database;
        if (database.CurrentTransaction is { } current)
        {
            await ApplyAsync(database, current, sql, cancellationToken);
            return;
        }

        await database
            .CreateExecutionStrategy()
            .ExecuteAsync(
                (database, sql),
                static async (state, token) =>
                {
                    await using var transaction = await state.database.BeginTransactionAsync(token);
                    await ApplyAsync(state.database, transaction, state.sql, token);
                    await transaction.CommitAsync(token);
                },
                cancellationToken
            );
    }

    /// <summary>Returns the SQL script that <see cref="ApplyAsync"/> executes for the context's
    /// current model, so that your own migration tooling can deploy the policies.</summary>
    /// <remarks>It reads only the model and opens no connection. The script is empty when the
    /// context selects no tables, and running it again leaves the same policies.
    /// <para>Run it as the owner of the tables, after the migrations are applied, and then run
    /// <see cref="VerifyAsync"/>. The script contains no transaction control: run it in one
    /// transaction, because a table has no tenant policy between its <c>DROP POLICY</c> and its
    /// <c>CREATE POLICY</c>. A table that the model maps without a schema resolves in the search
    /// path of the session that runs the script.</para>
    /// <para>Don't make the runtime login the owner of the tables so that it can run the script:
    /// an owner can remove the policies. Don't call this method from a migration, which would
    /// then deploy the model of the code that runs it; store the text and generate it again when
    /// the selected tables, their policy columns, the setting or the exempt roles change.</para></remarks>
    /// <param name="context">A context of the type that selects the tables. Only its model is
    /// used.</param>
    /// <returns>The statements for every selected table, or an empty string.</returns>
    /// <exception cref="InvalidOperationException">The model selects a table without declaring the
    /// setting with <see cref="TenantRowSecurityExtensions.HasRlsSetting"/>, or with a policy
    /// column or mapping that row security doesn't support.</exception>
    public static string GenerateApplyScript(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return string.Join(
            "\n",
            TenantRowSecurityExtensions
                .Targets(context.Model)
                .Select(TenantRowSecurityExtensions.ApplySql)
        );
    }

    private static async Task ApplyAsync(
        DatabaseFacade database,
        IDbContextTransaction transaction,
        string sql,
        CancellationToken cancellationToken
    )
    {
        if (
            database.GetDbConnection() is not NpgsqlConnection connection
            || transaction.GetDbTransaction() is not NpgsqlTransaction native
        )
            throw new InvalidOperationException(
                "Applying tenant row security needs a native PostgreSQL connection."
            );

        await using var command = RlsCommands.Command(sql, connection, native);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Connects with the restricted runtime login and certifies every table the context
    /// selects with <c>WithRls</c> or <c>WithRlsPolicy</c>: an ordinary table outside any
    /// partition or inheritance tree, RLS enabled and forced, exactly the
    /// expected <c>gloaming_tenant</c> policy for its column, setting and type, and no other
    /// permissive policy except, where the model declares exempt roles, a
    /// <c>gloaming_tenant_exempt</c> policy <c>FOR ALL TO</c> exactly those roles with
    /// unconditional clauses. It also certifies that the login, directly or through role
    /// membership, has no <c>SUPERUSER</c>, <c>BYPASSRLS</c>, <c>CREATEROLE</c>,
    /// <c>REPLICATION</c> or server file or program role, is no member of a declared exempt role,
    /// and does not own the database, a selected table or that table's schema. The login must
    /// have no <c>CREATE</c> on selected schemas and see an empty setting baseline, and it must
    /// hold no <c>TRUNCATE</c>, <c>REFERENCES</c> or <c>TRIGGER</c> on a selected table, which row
    /// security doesn't govern. Run it after
    /// <see cref="ApplyAsync"/>, at deployment or startup. Tables the model doesn't select are
    /// not checked.
    /// <para>Catalog checks run in a read-only transaction. To compare policy expressions exactly,
    /// PostgreSQL then renders the expected policies on temporary probe tables in a separate
    /// read-write transaction that is always rolled back. Use a writable endpoint, not a hot
    /// standby. The login needs <c>TEMPORARY</c> on the database and <c>USAGE</c> on the schema
    /// of any custom collation used by a policy column.</para></summary>
    /// <returns>The verified tables, with restrictive policies and exempt roles reported for
    /// review.</returns>
    /// <exception cref="InvalidOperationException">The context selects no tables, the login
    /// lacks <c>TEMPORARY</c>, or verification detects a deployment rule violation. Missing
    /// <c>TEMPORARY</c> names the database; each rule violation names the affected object and the
    /// rule.</exception>
    /// <exception cref="PostgresException">PostgreSQL refused an operation, such as resolving a
    /// custom collation in a schema on which the runtime login lacks <c>USAGE</c>.</exception>
    public static async Task<IReadOnlyList<TenantRowSecurityTable>> VerifyAsync(
        DbContext context,
        string runtimeConnection,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeConnection);

        var targets = TenantRowSecurityExtensions.Targets(context.Model);
        if (targets.Count == 0)
            throw new InvalidOperationException(
                $"{context.GetType().Name} selects no tables for tenant row security."
            );

        var violations = new List<string>();
        var verified = new List<TenantRowSecurityTable>();
        var probes = new List<Probe>();
        await using var connection = new NpgsqlConnection(runtimeConnection);
        await connection.OpenAsync(cancellationToken);
        await using (
            var transaction = await connection.BeginTransactionAsync(
                IsolationLevel.RepeatableRead,
                cancellationToken
            )
        )
        {
            string[] searchPath;
            await using (
                var command = RlsCommands.Command(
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
                [
                    .. targets
                        .SelectMany(target => target.ExemptRoles)
                        .Distinct()
                        .Order(StringComparer.Ordinal),
                ],
                violations,
                cancellationToken
            );
            foreach (var target in targets)
            {
                var (table, probe) = await VerifyTableAsync(
                    transaction,
                    searchPath,
                    role,
                    target,
                    violations,
                    cancellationToken
                );
                if (table is not null)
                    verified.Add(table);

                if (probe is not null)
                    probes.Add(probe);
            }

            await transaction.RollbackAsync(cancellationToken);
        }

        if (probes.Count > 0)
            await CompareWithProbesAsync(connection, probes, violations, cancellationToken);

        if (violations.Count > 0)
            throw new InvalidOperationException(
                "PostgreSQL tenant row security verification failed:"
                    + string.Concat(violations.Distinct().Select(violation => "\n- " + violation))
            );

        return verified;
    }

    /// <summary>Connects with a tenantless lane's login and certifies the login's side of the lane:
    /// the exempt role exists, and the login holds its privileges (<c>pg_has_role(current_user,
    /// role, 'USAGE')</c>, which is how PostgreSQL decides whether a <c>TO</c> role policy applies)
    /// and is neither a superuser nor <c>BYPASSRLS</c>, which skip row security on every table. The
    /// <c>gloaming_tenant_exempt</c> policies themselves are certified by
    /// <see cref="VerifyAsync"/>, from the tenant context's model; run both at deployment or
    /// startup, this one with the lane context's connection string. Nothing checks the lane's
    /// login at runtime: a login without the role fails closed, with permission errors or empty
    /// reads and rejected writes, without naming the cause.</summary>
    /// <param name="laneConnection">The connection string the lane context uses.</param>
    /// <param name="exemptRole">The exempt role the tenant context's model declares: an unquoted
    /// lowercase PostgreSQL role name.</param>
    /// <param name="cancellationToken">Cancels the open and the check.</param>
    /// <exception cref="ArgumentException"><paramref name="exemptRole"/> is not an unquoted
    /// lowercase role name other than <c>public</c>, <c>none</c> or a <c>pg_</c> role.</exception>
    /// <exception cref="InvalidOperationException">Verification detects a violation; each names
    /// the login or role and the rule.</exception>
    public static async Task VerifyLaneAsync(
        string laneConnection,
        string exemptRole,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(laneConnection);
        TenantRowSecurityExtensions.ValidateRole(exemptRole, nameof(exemptRole));

        await using var connection = new NpgsqlConnection(laneConnection);
        await connection.OpenAsync(cancellationToken);
        // Every name is qualified, including the operator, so the login's search path can't
        // substitute its own objects.
        await using var command = RlsCommands.Command(
            """
            SELECT r.rolname::pg_catalog.text, r.rolsuper, r.rolbypassrls,
                pg_catalog.to_regrole(@role) IS NOT NULL,
                COALESCE(pg_catalog.pg_has_role(r.oid, pg_catalog.to_regrole(@role), 'USAGE'), false)
            FROM pg_catalog.pg_roles r WHERE r.rolname OPERATOR(pg_catalog.=) current_user
            """,
            connection
        );
        command.Parameters.AddWithValue("role", exemptRole);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException(
                "PostgreSQL row security lane verification failed: the lane login was not found."
            );

        string login = RlsCommands.Name(reader.GetString(0));
        var violations = new List<string>();
        if (reader.GetBoolean(1))
            violations.Add($"role {login}: is a superuser, which bypasses row security.");

        if (reader.GetBoolean(2))
            violations.Add($"role {login}: has BYPASSRLS, which bypasses row security.");

        if (!reader.GetBoolean(3))
            violations.Add($"exempt role {exemptRole} does not exist.");
        else if (!reader.GetBoolean(4))
            violations.Add(
                $"role {login}: does not hold the privileges of exempt role {exemptRole}; grant the role to the lane login with INHERIT."
            );

        if (violations.Count > 0)
            throw new InvalidOperationException(
                "PostgreSQL row security lane verification failed:"
                    + string.Concat(violations.Select(violation => "\n- " + violation))
            );
    }

    // A deployed policy whose column passed its checks, awaiting PostgreSQL's rendering of the
    // expected predicate on the same column type and collation. When the table also carries
    // the lane's exempt policy, its deployed clauses await the rendering of that policy.
    private sealed record Probe(
        string Table,
        string Column,
        string Type,
        string? Collation,
        string Predicate,
        string Shape,
        string? Using,
        string? WithCheck
    )
    {
        internal bool Exempt { get; init; }
        internal string? ExemptUsing { get; init; }
        internal string? ExemptWithCheck { get; init; }
    }

    // The read-only verification transaction refuses CREATE, even for temporary tables. In a
    // separate transaction that is always rolled back, create the policy ApplyAsync deploys on a
    // temporary copy of each policy column and let PostgreSQL deparse it, under the same
    // pg_catalog-only search path as the deployed policies. Deparse output then compares exactly,
    // whatever grouping, casts and quoting a server version adds.
    private static async Task CompareWithProbesAsync(
        NpgsqlConnection connection,
        List<Probe> probes,
        List<string> violations,
        CancellationToken cancellationToken
    )
    {
        var sql = new StringBuilder(
            """
            SET TRANSACTION READ WRITE;
            SET LOCAL search_path = pg_catalog;

            """
        );
        string[] names =
        [
            .. probes.Select(
                (_, index) => "gloaming_rls_probe_" + index.ToString(CultureInfo.InvariantCulture)
            ),
        ];
        // The only dynamic fragments are generated table names, separately quoted column and
        // collation names, the allow-listed type, and the predicate ApplyAsync deploys.
        for (int index = 0; index < probes.Count; index++)
        {
            var probe = probes[index];
            string table = "pg_temp." + names[index];
            string collation = probe.Collation is null ? "" : " COLLATE " + probe.Collation;
            sql.Append(
                    CultureInfo.InvariantCulture,
                    $"CREATE TEMPORARY TABLE {table} ({RlsCommands.Quote(probe.Column)} {probe.Type}{collation});"
                )
                .AppendLine()
                .AppendLine(TenantRowSecurityExtensions.CreatePolicy(table, probe.Predicate));
            if (probe.Exempt)
                sql.AppendLine(TenantRowSecurityExtensions.CreateExemptPolicy(table, "PUBLIC"));
        }

        sql.Append(
            """
            SELECT probe.ordinality::int, p.polname::text, pg_get_expr(p.polqual, p.polrelid)
            FROM unnest(@probes) WITH ORDINALITY AS probe(name, ordinality)
            JOIN pg_class c ON c.relnamespace = pg_my_temp_schema() AND c.relname = probe.name
            JOIN pg_policy p ON p.polrelid = c.oid
            """
        );

        var expected = new string?[probes.Count];
        var expectedExempt = new string?[probes.Count];
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            await using (var command = RlsCommands.Command(sql.ToString(), connection, transaction))
            {
                command.Parameters.AddWithValue("probes", names);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var rendered =
                        reader.GetString(1) == TenantRowSecurityExtensions.ExemptPolicy
                            ? expectedExempt
                            : expected;
                    rendered[reader.GetInt32(0) - 1] = reader.GetString(2);
                }
            }

            // Nothing the probe created survives: rolling back drops the temporary tables. On
            // failure, disposing the transaction rolls it back instead.
            await transaction.RollbackAsync(cancellationToken);
        }

        for (int index = 0; index < probes.Count; index++)
        {
            var probe = probes[index];
            string rendered = expected[index]
                ?? throw new InvalidOperationException(
                    $"PostgreSQL tenant row security verification failed: the probe for {probe.Table} returned no policy."
                );
            foreach (
                var (clause, deployed) in new[]
                {
                    ("USING", probe.Using),
                    ("WITH CHECK", probe.WithCheck),
                }
            )
                if (!string.Equals(deployed, rendered, StringComparison.Ordinal))
                    violations.Add(
                        $"{probe.Table}: policy {TenantRowSecurityExtensions.Policy} {clause} {deployed ?? "(none)"} is not {probe.Shape}."
                    );

            if (!probe.Exempt)
                continue;

            string exempt = expectedExempt[index]
                ?? throw new InvalidOperationException(
                    $"PostgreSQL tenant row security verification failed: the probe for {probe.Table} returned no exempt policy."
                );
            foreach (
                var (clause, deployed) in new[]
                {
                    ("USING", probe.ExemptUsing),
                    ("WITH CHECK", probe.ExemptWithCheck),
                }
            )
                if (!string.Equals(deployed, exempt, StringComparison.Ordinal))
                    violations.Add(
                        $"{probe.Table}: policy {TenantRowSecurityExtensions.ExemptPolicy} {clause} {deployed ?? "(none)"} is not the unconditional exempt clause."
                    );
        }
    }

    private static async Task<string> VerifyRoleAsync(
        NpgsqlTransaction transaction,
        string setting,
        string[] exemptRoles,
        List<string> violations,
        CancellationToken cancellationToken
    )
    {
        // MEMBER includes all direct and transitive grants, regardless of INHERIT and SET.
        // Superusers appear to be members of every role; report their own attributes instead.
        // A member of an exempt role could reach the lane's policy, with SET ROLE or by
        // inheriting its privileges, so membership fails whatever INHERIT and SET it grants.
        await using var command = RlsCommands.Command(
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
                ),
                has_database_privilege(d.oid, 'TEMPORARY'),
                ARRAY(
                    SELECT format(CASE WHEN g.oid = r.oid THEN 'is exempt role %I'
                        ELSE 'is a member of exempt role %I' END, g.rolname)
                    FROM pg_roles g
                    WHERE g.rolname = ANY(@exempt)
                        AND (g.oid = r.oid OR (NOT r.rolsuper AND pg_has_role(r.oid, g.oid, 'MEMBER')))
                    ORDER BY g.rolname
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
        command.Parameters.AddWithValue("exempt", exemptRoles);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException(
                "PostgreSQL tenant row security verification failed: runtime role or database owner not found."
            );

        string role = RlsCommands.Name(reader.GetString(0));
        string database = RlsCommands.Name(reader.GetString(3));
        // A prerequisite of verification rather than a violation: without temporary probe tables
        // PostgreSQL can't render the expected policies to compare with the deployed ones.
        if (!reader.GetBoolean(8))
            throw new InvalidOperationException(
                $"PostgreSQL tenant row security verification requires the TEMPORARY privilege on database {database} for role {role}. The verifier creates temporary probe tables in a rolled-back transaction to render the expected policies; grant TEMPORARY to the runtime login."
            );

        if (reader.GetString(1) != reader.GetString(0))
            violations.Add(
                $"role {role}: the session user {RlsCommands.Name(reader.GetString(1))} switched to it; connect as the runtime login."
            );

        foreach (string reason in reader.GetFieldValue<string[]>(7))
            violations.Add($"role {role}: {reason}.");

        foreach (string reason in reader.GetFieldValue<string[]>(9))
            violations.Add($"role {role}: {reason}.");

        // Check ownership independently of the selected schemas. PostgreSQL makes the database
        // owner the implicit member of pg_database_owner, not a row in pg_auth_members.
        if (reader.GetBoolean(5))
            violations.Add($"role {role}: owns database {database}.");
        else if (reader.GetBoolean(6))
            violations.Add(
                $"role {role}: is a member of the owner role {RlsCommands.Name(reader.GetString(4))} of database {database}."
            );

        if (reader.GetBoolean(2))
            violations.Add($"role {role}: setting '{setting}' has a non-empty baseline.");

        return role;
    }

    private static async Task<(TenantRowSecurityTable? Table, Probe? Probe)> VerifyTableAsync(
        NpgsqlTransaction transaction,
        string[] searchPath,
        string role,
        TenantRowSecurityExtensions.PolicyTarget target,
        List<string> violations,
        CancellationToken cancellationToken
    )
    {
        string table =
            (target.Schema is null ? "" : RlsCommands.Name(target.Schema) + ".")
            + RlsCommands.Name(target.Table);
        string[] schemas = target.Schema is { } schema ? [schema] : searchPath;
        uint relation;
        (string Type, string? Collation)? column = null;
        await using (
            var command = RlsCommands.Command(
                """
                SELECT c.oid, c.relrowsecurity, c.relforcerowsecurity,
                    pg_has_role(current_user, c.relowner, 'MEMBER'),
                    has_schema_privilege(current_user, n.oid, 'CREATE'), n.nspname::text,
                    c.relkind IN ('r', 'p'), format_type(a.atttypid, NULL),
                    CASE WHEN @uuid THEN a.atttypid = 'uuid'::regtype
                        ELSE a.atttypid IN ('text'::regtype, 'varchar'::regtype) END,
                    schema_owner.rolname::text, schema_owner.oid = r.oid,
                    NOT r.rolsuper AND pg_has_role(r.oid, schema_owner.oid, 'MEMBER'),
                    format_type(a.atttypid, a.atttypmod), collation_schema.nspname::text,
                    col.collname::text,
                    ARRAY(
                        SELECT privilege.name
                        FROM unnest(ARRAY['TRUNCATE', 'REFERENCES', 'TRIGGER'])
                            WITH ORDINALITY AS privilege(name, position)
                        WHERE NOT r.rolsuper AND EXISTS (
                            SELECT 1 FROM pg_roles g
                            WHERE (g.oid = r.oid OR pg_has_role(r.oid, g.oid, 'MEMBER'))
                                AND CASE WHEN privilege.name = 'REFERENCES'
                                    THEN has_any_column_privilege(g.oid, c.oid, privilege.name)
                                    ELSE has_table_privilege(g.oid, c.oid, privilege.name) END)
                        ORDER BY privilege.position
                    ),
                    c.relkind = 'p' OR EXISTS (SELECT 1 FROM pg_inherits i
                        WHERE i.inhparent = c.oid OR i.inhrelid = c.oid)
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                JOIN pg_roles schema_owner ON schema_owner.oid = n.nspowner
                JOIN pg_roles r ON r.rolname = current_user
                LEFT JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0
                    AND NOT a.attisdropped AND a.attname = @column
                LEFT JOIN pg_collation col ON col.oid = a.attcollation
                LEFT JOIN pg_namespace collation_schema ON collation_schema.oid = col.collnamespace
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
                return (null, null);
            }

            string deployedSchema = RlsCommands.Name(reader.GetString(5));
            table = deployedSchema + "." + RlsCommands.Name(target.Table);
            if (!reader.GetBoolean(6))
            {
                violations.Add($"{table}: the resolved relation is not a table.");
                return (null, null);
            }

            // A query that names a partition or an inheritance parent or child applies only
            // that relation's own policies, so rows of the selected table could be read without
            // its policy. Only ordinary tables outside any such tree are supported.
            if (reader.GetBoolean(16))
            {
                violations.Add(
                    $"{table}: partitioned tables, partitions and inheritance parents or children are unsupported for tenant row security."
                );
                return (null, null);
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

            // Row security doesn't limit TRUNCATE, creating triggers or foreign-key checks. Like
            // the role attributes, a privilege held through any membership or PUBLIC counts.
            string[] ungoverned = reader.GetFieldValue<string[]>(15);
            if (ungoverned.Length > 0)
                violations.Add(
                    $"{table}: runtime role {role} holds {string.Join(", ", ungoverned)}, which row security does not govern."
                );

            // A schema owner can grant itself CREATE again and drop or rename objects in the
            // schema, so ownership fails whatever CREATE it currently holds. Superusers appear
            // to be members of every role; their own attribute is reported instead.
            if (reader.GetBoolean(10))
                violations.Add($"role {role}: owns schema {deployedSchema}.");
            else if (reader.GetBoolean(11))
                violations.Add(
                    $"role {role}: is a member of the owner role {RlsCommands.Name(reader.GetString(9))} of schema {deployedSchema}."
                );

            if (reader.GetBoolean(4))
                violations.Add($"role {role}: has CREATE on schema {deployedSchema}.");

            if (reader.IsDBNull(8))
                violations.Add(
                    $"{table}: policy column {RlsCommands.Name(target.Column)} is missing."
                );
            else if (!reader.GetBoolean(8) || !IsProbeType(reader.GetString(12)))
                violations.Add(
                    $"{table}: policy column {RlsCommands.Name(target.Column)} has unexpected type {reader.GetString(7)}; expected {ColumnTypes(target.ColumnType)}."
                );
            else
            {
                // Only the allow-listed type and quoted catalog names reach the probe's DDL.
                column = (
                    reader.GetString(12),
                    reader.IsDBNull(14)
                        ? null
                        : RlsCommands.Quote(reader.GetString(13))
                            + "."
                            + RlsCommands.Quote(reader.GetString(14))
                );
            }
        }

        var restrictive = new List<string>();
        string[] exemptRoles = [];
        Probe? probe = null;
        (string? Using, string? WithCheck)? exempt = null;
        bool found = false;
        await using (
            var command = RlsCommands.Command(
                """
                SELECT p.polname::text, p.polcmd = '*' AND p.polpermissive AND p.polroles = ARRAY[0::oid],
                    p.polpermissive, pg_get_expr(p.polqual, p.polrelid),
                    pg_get_expr(p.polwithcheck, p.polrelid),
                    EXISTS (SELECT 1 FROM pg_depend d
                        WHERE d.classid = 'pg_policy'::regclass AND d.objid = p.oid
                            AND d.refclassid = 'pg_operator'::regclass
                            AND d.refobjid NOT IN ('=(text,text)'::regoperator, '=(uuid,uuid)'::regoperator)),
                    p.polcmd = '*' AND p.polpermissive,
                    ARRAY(SELECT CASE WHEN role.oid = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(role.oid)::text END
                        FROM unnest(p.polroles) AS role(oid))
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
                // Only a table whose model declares exempt roles may carry the lane's policy;
                // anywhere else it is just another permissive policy that widens access.
                if (
                    name == TenantRowSecurityExtensions.ExemptPolicy
                    && target.ExemptRoles.Count > 0
                )
                {
                    exemptRoles =
                    [
                        .. reader.GetFieldValue<string[]>(7).Order(StringComparer.Ordinal),
                    ];
                    if (!reader.GetBoolean(6) || !exemptRoles.SequenceEqual(target.ExemptRoles))
                        violations.Add(
                            $"{table}: policy {name} must be permissive FOR ALL TO {string.Join(", ", target.ExemptRoles.Select(RlsCommands.Name))}; it is for {string.Join(", ", exemptRoles.Select(role => role == "PUBLIC" ? role : RlsCommands.Name(role)))}."
                        );

                    if (reader.GetBoolean(5))
                        violations.Add(
                            $"{table}: policy {name} depends on an unexpected operator."
                        );

                    exempt = (
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4)
                    );
                    continue;
                }

                if (name != TenantRowSecurityExtensions.Policy)
                {
                    if (reader.GetBoolean(2))
                        violations.Add(
                            $"{table}: extra permissive policy {RlsCommands.Name(name)} widens access."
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

                if (column is { } probeColumn)
                    probe = new(
                        table,
                        target.Column,
                        probeColumn.Type,
                        probeColumn.Collation,
                        TenantRowSecurityExtensions.Predicate(
                            target.Column,
                            target.Setting,
                            target.ColumnType
                        ),
                        $"the {target.ColumnType.ToString().ToLowerInvariant()} predicate on column {RlsCommands.Name(target.Column)} for setting '{target.Setting}'",
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4)
                    );
            }
        }

        if (!found)
            violations.Add($"{table}: policy {TenantRowSecurityExtensions.Policy} is missing.");

        if (target.ExemptRoles.Count > 0 && exempt is null)
            violations.Add(
                $"{table}: policy {TenantRowSecurityExtensions.ExemptPolicy} is missing."
            );

        if (probe is not null && exempt is { } exemptClauses)
            probe = probe with
            {
                ExemptUsing = exemptClauses.Using,
                ExemptWithCheck = exemptClauses.WithCheck,
                Exempt = true,
            };

        return (new(table, target.Column, target.Setting, restrictive, exemptRoles), probe);
    }

    // The types the column check admits, as format_type renders them with their modifier.
    private static bool IsProbeType(string type) =>
        type is "text" or "uuid" or "character varying"
        || (
            type.StartsWith("character varying(", StringComparison.Ordinal)
            && type.EndsWith(')')
            && type.Length > "character varying()".Length
            && type["character varying(".Length..^1].All(char.IsAsciiDigit)
        );

    private static string ColumnTypes(TenantColumnType type) =>
        type == TenantColumnType.Uuid ? "uuid" : "text or character varying";
}
