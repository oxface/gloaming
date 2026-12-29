using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

/// <summary>Deploys and verifies the PostgreSQL row security that a context's model declares with
/// <c>HasRls</c> and <c>HasRlsPolicy</c>.</summary>
/// <remarks>Apply the policies with the migration login, then verify them with the restricted
/// runtime login and with each tenantless lane's login.</remarks>
public static class TenantRls
{
    /// <summary>Deploys row security for every table that the context's model selects with
    /// <c>HasRls</c> or <c>HasRlsPolicy</c>.</summary>
    /// <remarks>
    /// <para>For each table it drops the reserved <c>gloaming_tenant</c> and
    /// <c>gloaming_tenant_exempt</c> policies if they exist, enables and forces RLS, and creates
    /// <c>gloaming_tenant</c> for the policy column, setting and column type, and
    /// <c>gloaming_tenant_exempt</c> where the model declares exempt roles. Running it again leaves
    /// the same policies. It does not touch tables the model doesn't select, other policies or
    /// grants. A context that selects no tables changes nothing; the verifier refuses it.</para>
    /// <para>Run it on a context connected as the migration authority, after the migrations are
    /// applied and before <see cref="VerifyAsync"/>. It runs in the context's current transaction,
    /// or otherwise in one transaction of its own through the context's execution strategy, so
    /// either every selected table gets its policies or none changes. A caller that supplies the
    /// transaction commits it before <see cref="VerifyAsync"/>, whose connection of the runtime
    /// login doesn't see the policies earlier, and rolls it back or disposes it on failure or
    /// cancellation; a transaction of its own is committed before the method returns. Each
    /// statement locks its table exclusively until that transaction ends. The statements take the
    /// connection string's <c>Command Timeout</c>, not EF's command timeout. The tables, policy
    /// columns and exempt roles must exist.</para>
    /// </remarks>
    /// <typeparam name="TContext">The context type that selects the tables.</typeparam>
    /// <param name="context">A context connected as the migration authority.</param>
    /// <param name="cancellationToken">Cancels the statements; not the commit of its own
    /// transaction.</param>
    /// <returns>A task that completes when the policies are applied.</returns>
    /// <exception cref="ArgumentException">A selected table's schema, name or policy column is
    /// blank, contains NUL or is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="PostgresException">PostgreSQL refused a statement, for example because a
    /// table, column or exempt role doesn't exist or the login doesn't own a table.</exception>
    /// <exception cref="InvalidOperationException">The model selects a table without declaring the
    /// setting or with a policy column or mapping that row security doesn't support, the context's
    /// connection is not an Npgsql connection, the transaction it runs in is not an Npgsql
    /// transaction, the context's current transaction has ended, or there is an ambient
    /// <c>System.Transactions</c> transaction, which the policies would not roll back
    /// with.</exception>
    /// <exception cref="TenantRlsCommitNotConfirmedException">The commit of its own transaction
    /// began and was not acknowledged: the policies may or may not be deployed. Running it again is
    /// safe. The context's execution strategy doesn't repeat that commit, and the caller's
    /// cancellation no longer applies to it.</exception>
    /// <exception cref="NpgsqlException">The server could not be reached, or the connection to it
    /// failed. A retrying execution strategy reports it inside <c>RetryLimitExceededException</c>.
    /// </exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the commit
    /// began, and the call then failed. When EF, the driver or an interceptor of the context
    /// reported another failure, as its own transaction began or from its statement, that exception
    /// is the inner one: it can be an unrelated database error. No policy is deployed, unless the
    /// context has a transaction: a statement can already have run in that one, so roll it
    /// back.</exception>
    public static async Task ApplyAsync<TContext>(
        TContext context,
        CancellationToken cancellationToken = default
    )
        where TContext : DbContext
    {
        string sql = CreateApplySql(context);
        if (sql.Length == 0)
            return;

        if (System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                "Applying tenant row security requires a context without an ambient transaction: the policies would not roll back with it."
            );

        var database = context.Database;
        if (database.CurrentTransaction is { } current)
        {
            if (CallerTransaction.FindOpen(context) is null)
                throw new InvalidOperationException(
                    "Applying tenant row security requires the caller's transaction to be open, or none."
                );

            await ApplyAsync(database, current, sql, cancellationToken);
            return;
        }

        await database
            .CreateExecutionStrategy()
            .ExecuteAsync(
                (database, sql, contextType: context.GetType()),
                static async (state, token) =>
                {
                    var transaction = await CallerCancellation.AwaitAndTranslateAsync(
                        state.database.BeginTransactionAsync(token),
                        token
                    );
                    try
                    {
                        await ApplyAsync(state.database, transaction, state.sql, token);
                        await CommitAsync(transaction, state.contextType);
                    }
                    catch
                    {
                        // Keep the deployment's failure primary if cleanup also fails: the strategy
                        // would repeat an unconfirmed commit for a transient cleanup failure.
                        try
                        {
                            await transaction.DisposeAsync();
                        }
                        catch (Exception) { }

                        throw;
                    }

                    await transaction.DisposeAsync();
                },
                cancellationToken
            );
    }

    // Without the caller's token: a commit cancelled in flight leaves its outcome unknown, as one
    // that fails does. The execution strategy doesn't repeat this exception.
    private static async Task CommitAsync(IDbContextTransaction transaction, Type contextType)
    {
        try
        {
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception failure)
        {
            throw new TenantRlsCommitNotConfirmedException(contextType, failure);
        }
    }

    /// <summary>Returns the SQL script that <see cref="ApplyAsync"/> executes for the context's
    /// current model, so that your own migration tooling can deploy the policies.</summary>
    /// <remarks>
    /// <para>It reads only the model and opens no connection. The script is empty when the context
    /// selects no tables, and running it again leaves the same policies.</para>
    /// <para>Run it as the owner of the tables, after the migrations are applied, and then run
    /// <see cref="VerifyAsync"/>. The script contains no transaction control: run it in one
    /// transaction, because a table has no tenant policy between its <c>DROP POLICY</c> and its
    /// <c>CREATE POLICY</c>. A table that the model maps without a schema resolves in the search
    /// path of the session that runs the script.</para>
    /// <para>Don't make the runtime login the owner of the tables so that it can run the script: an
    /// owner can remove the policies. Don't call this method from a migration, which would then
    /// deploy the model of the code that runs it; store the text and generate it again when the
    /// selected tables, their policy columns, the setting or the exempt roles change.</para>
    /// </remarks>
    /// <param name="context">A context of the type that selects the tables. Only its model is
    /// used.</param>
    /// <returns>The statements for every selected table, or an empty string.</returns>
    /// <exception cref="ArgumentException">A selected table's schema, name or policy column is
    /// blank, contains NUL or is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="InvalidOperationException">The model selects a table without declaring the
    /// setting with <see cref="TenantRlsModelBuilderExtensions.HasRlsSetting"/>, or with a policy
    /// column or mapping that row security doesn't support.</exception>
    public static string CreateApplySql(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return string.Join("\n", NamedTargets(context).Select(RlsPolicySql.ApplySql));
    }

    private static async Task ApplyAsync(
        DatabaseFacade database,
        IDbContextTransaction transaction,
        string sql,
        CancellationToken cancellationToken
    )
    {
        var connection = database.GetDbConnection();
        var native = transaction.GetDbTransaction();
        if (connection is not NpgsqlConnection || native is not NpgsqlTransaction)
            throw new InvalidOperationException(
                "Applying tenant row security needs a native PostgreSQL connection."
            );

        await using var command = RlsCommands.Command(sql, connection, native);
        await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
    }

    /// <summary>Verifies, on a connection of the restricted runtime login, the deployed row
    /// security of every table that the context's model selects with <c>HasRls</c> or
    /// <c>HasRlsPolicy</c>.</summary>
    /// <remarks>
    /// <para>Each table must be an ordinary table outside any partition or inheritance tree, with
    /// RLS enabled and forced, exactly the expected <c>gloaming_tenant</c> policy for its column,
    /// setting and type, and no other permissive policy except, where the model declares exempt
    /// roles, a <c>gloaming_tenant_exempt</c> policy <c>FOR ALL TO</c> exactly those roles with
    /// unconditional clauses.</para>
    /// <para>The login, directly or through role membership, must have no <c>SUPERUSER</c>,
    /// <c>BYPASSRLS</c>, <c>CREATEROLE</c>, <c>REPLICATION</c> or server file or program role, be
    /// no member of a declared exempt role, and not own the database, a selected table or that
    /// table's schema. It must have no <c>CREATE</c> on selected schemas, see an empty setting
    /// baseline and hold no <c>TRUNCATE</c>, <c>REFERENCES</c> or <c>TRIGGER</c> on a selected
    /// table, which row security doesn't govern. A session that runs as another role than the one
    /// it authenticated as fails.</para>
    /// <para>Run it after <see cref="ApplyAsync"/>, at deployment or startup. Tables the model
    /// doesn't select are not checked. Catalog checks run in a read-only transaction. To compare
    /// policy expressions exactly, PostgreSQL then renders the expected policies on temporary probe
    /// tables in a separate read-write transaction. It begins both itself and always rolls them
    /// back. Use a writable endpoint, not a hot standby. The login needs <c>TEMPORARY</c> on the
    /// database and <c>USAGE</c> on the schema of any custom collation used by a policy
    /// column.</para>
    /// <para>It checks the session of the connection that you pass, and leaves it open and as it
    /// was. Open the connection for this call: a search path set on it before decides which table
    /// a mapping without a schema means. A pass says nothing about another login or
    /// database.</para>
    /// </remarks>
    /// <param name="context">A context of the type that selects the tables. Only its model is used,
    /// and it is checked before the first statement is sent.</param>
    /// <param name="runtimeConnection">An open Npgsql connection of the restricted runtime login,
    /// to the database and with the search path that the application uses. It has no transaction on
    /// it, neither one begun through Npgsql nor one begun with SQL text.</param>
    /// <param name="cancellationToken">Cancels the checks.</param>
    /// <returns>The verified tables, with restrictive policies and exempt roles reported for
    /// review.</returns>
    /// <exception cref="ArgumentException">A selected table's schema, name or policy column is
    /// blank, contains NUL or is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="InvalidOperationException">The context selects no tables or has a selection
    /// that <see cref="CreateApplySql"/> refuses; the connection is not open, has a transaction or
    /// is not an Npgsql connection; an ambient <c>System.Transactions</c> transaction is current;
    /// the login lacks <c>TEMPORARY</c>; or verification detects a deployment rule violation.
    /// Missing <c>TEMPORARY</c> names the database; each rule violation names the affected object
    /// and the rule.</exception>
    /// <exception cref="PostgresException">PostgreSQL refused an operation, such as resolving a
    /// custom collation in a schema on which the runtime login lacks <c>USAGE</c>.</exception>
    /// <exception cref="NpgsqlException">The connection to the server failed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled. When the driver
    /// reported another failure after that, that exception is the inner one: it can be an unrelated
    /// database error.</exception>
    public static async Task<IReadOnlyList<TenantRlsTable>> VerifyAsync(
        DbContext context,
        DbConnection runtimeConnection,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(runtimeConnection);

        var (violations, verified) = await CheckSessionAsync(
            runtimeConnection,
            SelectedTargets(context),
            cancellationToken
        );
        if (violations.Count > 0)
            throw new InvalidOperationException(
                "PostgreSQL tenant row security verification failed:"
                    + string.Concat(violations.Select(violation => "\n- " + violation))
            );

        return verified;
    }

    /// <summary>Verifies, on a connection of a tenantless lane's login, that the login can use the
    /// exempt role's policy.</summary>
    /// <remarks>
    /// <para>The exempt role must exist, and the login must hold its privileges
    /// (<c>pg_has_role(current_user, role, 'USAGE')</c>, which is how PostgreSQL decides whether a
    /// <c>TO</c> role policy applies) and be neither a superuser nor <c>BYPASSRLS</c>, which skip
    /// row security on every table. A session that runs as another role than the one it
    /// authenticated as fails.</para>
    /// <para>The <c>gloaming_tenant_exempt</c> policies themselves are verified by
    /// <see cref="VerifyAsync"/>, from the tenant context's model. Run both at deployment or
    /// startup, this one on a connection like the lane context's. Nothing checks the lane's login
    /// at runtime: a login without the role fails closed, with permission errors or empty reads and
    /// rejected writes, without naming the cause.</para>
    /// <para>It sends its one query in a transaction that it begins itself and always rolls back,
    /// and leaves the connection open.</para>
    /// </remarks>
    /// <param name="laneConnection">An open Npgsql connection of the lane's login, to the database
    /// that the lane uses. It has no transaction on it, neither one begun through Npgsql nor one
    /// begun with SQL text.</param>
    /// <param name="exemptRole">The exempt role the tenant context's model declares: an unquoted
    /// lowercase PostgreSQL role name. It is checked before the query is sent.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>A task that completes when the login has passed.</returns>
    /// <exception cref="ArgumentException"><paramref name="exemptRole"/> is not an unquoted
    /// lowercase role name other than <c>public</c>, <c>none</c> or a <c>pg_</c> role.</exception>
    /// <exception cref="InvalidOperationException">The connection is not open, has a transaction or
    /// is not an Npgsql connection; an ambient <c>System.Transactions</c> transaction is current;
    /// or verification detects a violation. Each violation names the login or role and the
    /// rule.</exception>
    /// <exception cref="PostgresException">PostgreSQL refused the query, for example because the
    /// login has no <c>SELECT</c> on <c>pg_stat_activity</c>.</exception>
    /// <exception cref="NpgsqlException">The connection to the server failed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled. When the driver
    /// reported another failure after that, that exception is the inner one: it can be an unrelated
    /// database error.</exception>
    public static async Task VerifyLaneAsync(
        DbConnection laneConnection,
        string exemptRole,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(laneConnection);
        TenantRlsMetadata.ValidateRole(exemptRole, nameof(exemptRole));

        var violations = await CheckLaneSessionAsync(laneConnection, exemptRole, cancellationToken);
        if (violations.Count > 0)
            throw new InvalidOperationException(
                "PostgreSQL row security lane verification failed:"
                    + string.Concat(violations.Select(violation => "\n- " + violation))
            );
    }

    internal static IReadOnlyList<PolicyTarget> SelectedTargets(DbContext context)
    {
        var targets = NamedTargets(context);
        if (targets.Count == 0)
            throw new InvalidOperationException(
                $"{context.GetType().Name} selects no tables for tenant row security."
            );

        return targets;
    }

    // The tables that the model selects, whose names deployment and verification take to
    // PostgreSQL.
    private static IReadOnlyList<PolicyTarget> NamedTargets(DbContext context)
    {
        var targets = TenantRlsMetadata.Targets(context.Model);
        foreach (var target in targets)
        {
            string entity = target.Entity;
            if (target.Schema is { } schema)
                RlsCommands.Identifier(schema, $"schema of entity '{entity}'", nameof(context));

            RlsCommands.Identifier(target.Table, $"table of entity '{entity}'", nameof(context));
            RlsCommands.Identifier(
                target.Column,
                $"policy column of entity '{entity}'",
                nameof(context)
            );
        }

        return targets;
    }

    // What VerifyAsync and the registered storage verification share: the violations before they
    // become the text of one message.
    internal static async Task<(
        IReadOnlyList<string> Violations,
        IReadOnlyList<TenantRlsTable> Verified
    )> CheckSessionAsync(
        DbConnection connection,
        IReadOnlyList<PolicyTarget> targets,
        CancellationToken cancellationToken
    ) => RlsRules.Apply(await ReadFactsAsync(connection, targets, cancellationToken));

    internal static async Task<IReadOnlyList<string>> CheckLaneSessionAsync(
        DbConnection connection,
        string exemptRole,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await BeginCatalogReadAsync(connection, cancellationToken);

        // Every name is qualified, including the operator, so the login's search path can't
        // substitute its own objects. pg_stat_activity keeps the login that authenticated: SET
        // SESSION AUTHORIZATION moves session_user along with current_user.
        await using var command = RlsCommands.Command(
            """
            SELECT r.rolname::pg_catalog.text, r.rolsuper, r.rolbypassrls,
                pg_catalog.to_regrole(@role) IS NOT NULL,
                COALESCE(pg_catalog.pg_has_role(r.oid, pg_catalog.to_regrole(@role), 'USAGE'), false),
                a.usename::pg_catalog.text
            FROM pg_catalog.pg_roles r
            JOIN pg_catalog.pg_stat_activity a
                ON a.pid OPERATOR(pg_catalog.=) pg_catalog.pg_backend_pid()
            WHERE r.rolname OPERATOR(pg_catalog.=) current_user
            """,
            connection,
            transaction
        );
        RlsCommands.Parameter(command, "role", exemptRole);
        var lanes = await DriverRows.ReadAsync(
            command,
            reader => LaneViolations(reader, exemptRole),
            cancellationToken
        );
        return lanes.Count > 0
            ? lanes[0]
            : throw new InvalidOperationException(
                "PostgreSQL row security lane verification failed: the lane login was not found."
            );
    }

    private static List<string> LaneViolations(DbDataReader reader, string exemptRole)
    {
        string login = RlsCommands.Name(reader.GetString(0));
        var violations = new List<string>();
        if (reader.GetString(5) != reader.GetString(0))
            violations.Add(
                $"role {login}: the session authenticated as {RlsCommands.Name(reader.GetString(5))} and switched to it; remove the SET ROLE or SET SESSION AUTHORIZATION, or reset the pooled connection."
            );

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

        return violations;
    }

    private static async Task<RlsFacts> ReadFactsAsync(
        DbConnection connection,
        IReadOnlyList<PolicyTarget> targets,
        CancellationToken cancellationToken
    )
    {
        RlsFacts.Login login;
        var tables = new List<RlsFacts.Table>();
        await using (var transaction = await BeginCatalogReadAsync(connection, cancellationToken))
        {
            string[] searchPath;
            await using (
                var command = RlsCommands.Command(
                    """
                    SET TRANSACTION READ ONLY;
                    SELECT pg_catalog.current_schemas(true)::pg_catalog.text[];
                    SET LOCAL search_path = pg_catalog, pg_temp;
                    SET LOCAL quote_all_identifiers = off;
                    """,
                    connection,
                    transaction
                )
            )
                searchPath = (string[])
                    (await DriverCallCancellation.ExecuteScalarAsync(command, cancellationToken))!;

            // Resolve unqualified model tables in the original runtime search path. Deparse under
            // pg_catalog so non-built-in policy functions/operators/collations stay qualified.
            // Name pg_temp last: left out, a temporary table of the session would stand in for a
            // catalog of the same name.
            login = await ReadLoginAsync(
                transaction,
                targets[0].Setting,
                [
                    .. targets
                        .SelectMany(target => target.ExemptRoles)
                        .Distinct()
                        .Order(StringComparer.Ordinal),
                ],
                cancellationToken
            );
            foreach (var target in targets)
                tables.Add(
                    new(
                        target,
                        await ReadRelationAsync(transaction, searchPath, target, cancellationToken)
                    )
                );

            await RollbackAsync(transaction, cancellationToken);
        }

        await ReadExpectedAsync(connection, tables, cancellationToken);
        return new(login, tables);
    }

    // Every verification starts here, so that all of them refuse the same connections. Beginning a
    // transaction is also how Npgsql tells that the caller began one with SQL text.
    private static async Task<DbTransaction> BeginCatalogReadAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        if (System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException(
                "Verifying tenant row security requires a connection without an ambient transaction; it begins its own."
            );

        if (connection is not NpgsqlConnection)
            throw new InvalidOperationException(
                "Verifying tenant row security needs a native PostgreSQL connection."
            );

        // Npgsql sends the begin with the next statement, so this call ends with a refusal or with
        // the caller's own token.
        try
        {
            return await connection.BeginTransactionAsync(
                IsolationLevel.RepeatableRead,
                cancellationToken
            );
        }
        catch (InvalidOperationException refusal)
        {
            throw new InvalidOperationException(
                "Verifying tenant row security requires an open connection without a transaction; it begins its own.",
                refusal
            );
        }
    }

    private static Task RollbackAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        return DriverCallCancellation.AwaitAndTranslateAsync(StartAsync(), cancellationToken);

        async Task StartAsync() => await transaction.RollbackAsync(cancellationToken);
    }

    // The read-only verification transaction refuses CREATE, even for temporary tables. In a
    // separate transaction that is always rolled back, create the policy ApplyAsync deploys on a
    // temporary copy of each policy column and let PostgreSQL deparse it, under the same search
    // path and quoting as the deployed policies. Deparse output then compares exactly, whatever
    // grouping, casts and quoting a server version adds.
    private static async Task ReadExpectedAsync(
        DbConnection connection,
        List<RlsFacts.Table> tables,
        CancellationToken cancellationToken
    )
    {
        int[] probes =
        [
            .. Enumerable
                .Range(0, tables.Count)
                .Where(index => RlsRules.ComparablePolicy(tables[index]) is not null),
        ];
        if (probes.Length == 0)
            return;

        var sql = new StringBuilder(
            """
            SET TRANSACTION READ WRITE;
            SET LOCAL search_path = pg_catalog, pg_temp;
            SET LOCAL quote_all_identifiers = off;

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
        for (int index = 0; index < probes.Length; index++)
        {
            var facts = tables[probes[index]];
            var target = facts.Target;
            var column = facts.Relation!.Column!;
            string table = "pg_temp." + names[index];
            string collation = column.Collation is null ? "" : " COLLATE " + column.Collation;
            sql.Append(
                    CultureInfo.InvariantCulture,
                    $"CREATE TEMPORARY TABLE {table} ({RlsCommands.Quote(target.Column)} {column.DeclaredType}{collation});"
                )
                .AppendLine()
                .AppendLine(
                    RlsPolicySql.CreatePolicy(
                        table,
                        RlsPolicySql.Predicate(target.Column, target.Setting, target.ColumnType)
                    )
                );
            if (RlsRules.ExemptPolicy(facts) is not null)
                sql.AppendLine(RlsPolicySql.CreateExemptPolicy(table, "PUBLIC"));
        }

        sql.Append(
            """
            SELECT probe.ordinality::int, p.polname::text, pg_get_expr(p.polqual, p.polrelid)
            FROM unnest(@probes) WITH ORDINALITY AS probe(name, ordinality)
            JOIN pg_class c ON c.relnamespace = pg_my_temp_schema() AND c.relname = probe.name
            JOIN pg_policy p ON p.polrelid = c.oid
            """
        );

        var expected = new string?[probes.Length];
        var expectedExempt = new string?[probes.Length];
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            await using (var command = RlsCommands.Command(sql.ToString(), connection, transaction))
            {
                RlsCommands.Parameter(command, "probes", names);
                var policies = await DriverRows.ReadAsync(
                    command,
                    reader =>
                        (
                            Probe: reader.GetInt32(0),
                            Name: reader.GetString(1),
                            Predicate: reader.GetString(2)
                        ),
                    cancellationToken
                );
                foreach (var (probe, name, predicate) in policies)
                {
                    var rendered = name == RlsPolicySql.ExemptPolicy ? expectedExempt : expected;
                    rendered[probe - 1] = predicate;
                }
            }

            // Nothing the probe created survives: rolling back drops the temporary tables. On
            // failure, disposing the transaction rolls it back instead.
            await RollbackAsync(transaction, cancellationToken);
        }

        for (int index = 0; index < probes.Length; index++)
            tables[probes[index]] = tables[probes[index]] with
            {
                Expected = new(expected[index], expectedExempt[index]),
            };
    }

    private static async Task<RlsFacts.Login> ReadLoginAsync(
        DbTransaction transaction,
        string setting,
        string[] exemptRoles,
        CancellationToken cancellationToken
    )
    {
        // pg_stat_activity keeps the login that authenticated: SET SESSION AUTHORIZATION moves
        // session_user along with current_user.
        // MEMBER includes all direct and transitive grants, regardless of INHERIT and SET.
        // Superusers appear to be members of every role; report their own attributes instead.
        // A member of an exempt role could reach the lane's policy, with SET ROLE or by
        // inheriting its privileges, so membership fails whatever INHERIT and SET it grants.
        await using var command = RlsCommands.Command(
            """
            SELECT current_user::text,
                (SELECT a.usename::text FROM pg_stat_activity a WHERE a.pid = pg_backend_pid()),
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
            transaction.Connection!,
            transaction
        );
        RlsCommands.Parameter(command, "setting", setting);
        RlsCommands.Parameter(command, "exempt", exemptRoles);
        var logins = await DriverRows.ReadAsync(
            command,
            reader => Login(reader, setting),
            cancellationToken
        );
        return logins.Count > 0
            ? logins[0]
            : throw new InvalidOperationException(
                "PostgreSQL tenant row security verification failed: runtime role or database owner not found."
            );
    }

    private static RlsFacts.Login Login(DbDataReader reader, string setting)
    {
        // A prerequisite of verification rather than a violation: without temporary probe tables
        // PostgreSQL can't render the expected policies to compare with the deployed ones.
        if (!reader.GetBoolean(8))
            throw new InvalidOperationException(
                $"PostgreSQL tenant row security verification requires the TEMPORARY privilege on database {RlsCommands.Name(reader.GetString(3))} for role {RlsCommands.Name(reader.GetString(0))}. The verifier creates temporary probe tables in a rolled-back transaction to render the expected policies; grant TEMPORARY to the runtime login."
            );

        return new(
            CurrentUser: reader.GetString(0),
            AuthenticatedUser: reader.GetString(1),
            Setting: setting,
            HasSettingBaseline: reader.GetBoolean(2),
            Database: reader.GetString(3),
            DatabaseOwner: reader.GetString(4),
            OwnsDatabase: reader.GetBoolean(5),
            IsMemberOfDatabaseOwner: reader.GetBoolean(6),
            PrivilegedReasons: reader.GetFieldValue<string[]>(7),
            ExemptReasons: reader.GetFieldValue<string[]>(9)
        );
    }

    private static async Task<RlsFacts.Relation?> ReadRelationAsync(
        DbTransaction transaction,
        string[] searchPath,
        PolicyTarget target,
        CancellationToken cancellationToken
    )
    {
        string[] schemas = target.Schema is { } schema ? [schema] : searchPath;
        IReadOnlyList<(uint Oid, RlsFacts.Relation Relation)> found;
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
                transaction.Connection!,
                transaction
            )
        )
        {
            RlsCommands.Parameter(command, "schemas", schemas);
            RlsCommands.Parameter(command, "table", target.Table);
            RlsCommands.Parameter(command, "column", target.Column);
            RlsCommands.Parameter(command, "uuid", target.ColumnType == TenantColumnType.Uuid);
            found = await DriverRows.ReadAsync(
                command,
                reader => (reader.GetFieldValue<uint>(0), Relation(reader)),
                cancellationToken
            );
        }

        if (found.Count == 0)
            return null;

        var (oid, relation) = found[0];

        // A refused relation's policies are not read: pg_get_expr waits for a lock on the
        // relation, which would replace the reason with a timeout.
        if (!relation.IsTable || relation.IsInHierarchy)
            return relation;

        return relation with
        {
            Policies = await ReadPoliciesAsync(transaction, oid, cancellationToken),
        };
    }

    private static RlsFacts.Relation Relation(DbDataReader reader) =>
        new(
            Schema: reader.GetString(5),
            IsTable: reader.GetBoolean(6),
            IsInHierarchy: reader.GetBoolean(16),
            IsRlsEnabled: reader.GetBoolean(1),
            IsRlsForced: reader.GetBoolean(2),
            IsOwnedByLogin: reader.GetBoolean(3),
            UngovernedPrivileges: reader.GetFieldValue<string[]>(15),
            SchemaOwner: reader.GetString(9),
            OwnsSchema: reader.GetBoolean(10),
            IsMemberOfSchemaOwner: reader.GetBoolean(11),
            HasCreateOnSchema: reader.GetBoolean(4),
            Column: reader.IsDBNull(8)
                ? null
                : new(
                    HasExpectedType: reader.GetBoolean(8),
                    Type: reader.GetString(7),
                    DeclaredType: reader.GetString(12),
                    Collation: reader.IsDBNull(14)
                        ? null
                        : RlsCommands.Quote(reader.GetString(13))
                            + "."
                            + RlsCommands.Quote(reader.GetString(14))
                ),
            Policies: []
        );

    private static async Task<IReadOnlyList<RlsFacts.Policy>> ReadPoliciesAsync(
        DbTransaction transaction,
        uint relation,
        CancellationToken cancellationToken
    )
    {
        await using var command = RlsCommands.Command(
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
            transaction.Connection!,
            transaction
        );
        // DbType has no member for an oid; PostgreSQL casts a bigint to one implicitly.
        RlsCommands.Parameter(command, "relation", (long)relation);
        return await DriverRows.ReadAsync(
            command,
            reader => new RlsFacts.Policy(
                Name: reader.GetString(0),
                IsPermissive: reader.GetBoolean(2),
                IsPermissiveForAll: reader.GetBoolean(6),
                IsPermissiveForAllToPublic: reader.GetBoolean(1),
                Roles: reader.GetFieldValue<string[]>(7),
                Using: reader.IsDBNull(3) ? null : reader.GetString(3),
                WithCheck: reader.IsDBNull(4) ? null : reader.GetString(4),
                HasUnexpectedOperator: reader.GetBoolean(5)
            ),
            cancellationToken
        );
    }
}
