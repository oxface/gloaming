using System.Data;
using System.Globalization;
using System.Text;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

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
    /// applied and before <see cref="VerifyAsync(DbContext, string, CancellationToken)"/>. It runs
    /// in the context's current transaction, or otherwise in one transaction of its own through the
    /// context's execution strategy, so either every selected table gets its policies or none
    /// changes. A caller that supplies the transaction commits it before
    /// <see cref="VerifyAsync(DbContext, string, CancellationToken)"/>, which connects separately,
    /// and rolls it back or disposes it on failure or cancellation; a transaction of its own is
    /// committed before the method returns. Each statement locks its table exclusively until that
    /// transaction ends. The statements take the connection string's <c>Command Timeout</c>, not
    /// EF's command timeout. The tables, policy columns and exempt roles must exist.</para>
    /// </remarks>
    /// <typeparam name="TContext">The context type that selects the tables.</typeparam>
    /// <param name="context">A context connected as the migration authority.</param>
    /// <param name="cancellationToken">Cancels the statements; not the commit of its own
    /// transaction.</param>
    /// <returns>A task that completes when the policies are applied.</returns>
    /// <exception cref="ArgumentException">A selected table's schema, name or policy column is
    /// longer than 63 UTF-8 bytes.</exception>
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
    /// <exception cref="OperationCanceledException">The token was cancelled; a commit that has begun
    /// is not cancelled.</exception>
    public static async Task ApplyAsync<TContext>(
        TContext context,
        CancellationToken cancellationToken = default
    )
        where TContext : DbContext
    {
        string sql = GenerateApplyScript(context);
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
                    var transaction = await state.database.BeginTransactionAsync(token);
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
    /// <see cref="VerifyAsync(DbContext, string, CancellationToken)"/>. The script contains no
    /// transaction control: run it in one transaction, because a table has no tenant policy between
    /// its <c>DROP POLICY</c> and its <c>CREATE POLICY</c>. A table that the model maps without a
    /// schema resolves in the search path of the session that runs the script.</para>
    /// <para>Don't make the runtime login the owner of the tables so that it can run the script: an
    /// owner can remove the policies. Don't call this method from a migration, which would then
    /// deploy the model of the code that runs it; store the text and generate it again when the
    /// selected tables, their policy columns, the setting or the exempt roles change.</para>
    /// </remarks>
    /// <param name="context">A context of the type that selects the tables. Only its model is
    /// used.</param>
    /// <returns>The statements for every selected table, or an empty string.</returns>
    /// <exception cref="ArgumentException">A selected table's schema, name or policy column is
    /// longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="InvalidOperationException">The model selects a table without declaring the
    /// setting with <see cref="TenantRlsModelBuilderExtensions.HasRlsSetting"/>, or with a policy
    /// column or mapping that row security doesn't support.</exception>
    public static string GenerateApplyScript(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return string.Join(
            "\n",
            NamedTargets(context).Select(TenantRlsModelBuilderExtensions.ApplySql)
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

    /// <summary>Connects with the restricted runtime login and verifies the deployed row security
    /// of every table that the context's model selects with <c>HasRls</c> or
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
    /// tables in a separate read-write transaction that is always rolled back. Use a writable
    /// endpoint, not a hot standby. The login needs <c>TEMPORARY</c> on the database and
    /// <c>USAGE</c> on the schema of any custom collation used by a policy column.</para>
    /// </remarks>
    /// <param name="context">A context of the type that selects the tables. Only its model is
    /// used.</param>
    /// <param name="runtimeConnection">The connection string of the restricted runtime
    /// login.</param>
    /// <param name="cancellationToken">Cancels the open and the checks.</param>
    /// <returns>The verified tables, with restrictive policies and exempt roles reported for
    /// review.</returns>
    /// <exception cref="ArgumentException">The connection string is blank or malformed, or a
    /// selected table's schema, name or policy column is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="InvalidOperationException">The context selects no tables or has a selection
    /// that <see cref="GenerateApplyScript"/> refuses, the login lacks <c>TEMPORARY</c>, or
    /// verification detects a deployment rule violation. Missing <c>TEMPORARY</c> names the
    /// database; each rule violation names the affected object and the rule.</exception>
    /// <exception cref="PostgresException">PostgreSQL refused an operation, such as resolving a
    /// custom collation in a schema on which the runtime login lacks <c>USAGE</c>.</exception>
    /// <exception cref="NpgsqlException">The server could not be reached, or the connection to it
    /// failed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static async Task<IReadOnlyList<TenantRlsTable>> VerifyAsync(
        DbContext context,
        string runtimeConnection,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeConnection);

        var targets = SelectedTargets(context);
        await using var connection = new NpgsqlConnection(runtimeConnection);
        await connection.OpenAsync(cancellationToken);
        return await VerifySessionAsync(connection, targets, cancellationToken);
    }

    /// <summary>Verifies the tables that the context selects on a connection from the restricted
    /// runtime login's data source.</summary>
    /// <remarks>The checks are those of
    /// <see cref="VerifyAsync(DbContext, string, CancellationToken)"/>. It opens one connection
    /// from the data source and closes it before it returns, and it never disposes the data source.
    /// It checks the session on that connection; a pool may have used the connection
    /// before.</remarks>
    /// <param name="context">A context of the type that selects the tables. Only its model is
    /// used.</param>
    /// <param name="runtimeDataSource">The data source that connects as the restricted runtime
    /// login.</param>
    /// <param name="cancellationToken">Cancels the open and the checks.</param>
    /// <returns>The verified tables, with restrictive policies and exempt roles reported for
    /// review.</returns>
    /// <exception cref="ArgumentException">A selected table's schema, name or policy column is
    /// longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="InvalidOperationException">The context selects no tables or has a selection
    /// that <see cref="GenerateApplyScript"/> refuses, the login lacks <c>TEMPORARY</c>, or
    /// verification detects a deployment rule violation.</exception>
    /// <exception cref="PostgresException">PostgreSQL refused an operation.</exception>
    /// <exception cref="NpgsqlException">The server could not be reached, or the connection to it
    /// failed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static async Task<IReadOnlyList<TenantRlsTable>> VerifyAsync(
        DbContext context,
        NpgsqlDataSource runtimeDataSource,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(runtimeDataSource);

        var targets = SelectedTargets(context);
        await using var connection = await runtimeDataSource.OpenConnectionAsync(cancellationToken);
        return await VerifySessionAsync(connection, targets, cancellationToken);
    }

    /// <summary>Connects with a tenantless lane's login and verifies that the login can use the
    /// exempt role's policy.</summary>
    /// <remarks>
    /// <para>The exempt role must exist, and the login must hold its privileges
    /// (<c>pg_has_role(current_user, role, 'USAGE')</c>, which is how PostgreSQL decides whether a
    /// <c>TO</c> role policy applies) and be neither a superuser nor <c>BYPASSRLS</c>, which skip
    /// row security on every table. A session that runs as another role than the one it
    /// authenticated as fails.</para>
    /// <para>The <c>gloaming_tenant_exempt</c> policies themselves are verified by
    /// <see cref="VerifyAsync(DbContext, string, CancellationToken)"/>, from the tenant context's
    /// model. Run both at deployment or startup, this one with the lane context's connection
    /// string. Nothing checks the lane's login at runtime: a login without the role fails closed,
    /// with permission errors or empty reads and rejected writes, without naming the cause.</para>
    /// </remarks>
    /// <param name="laneConnection">The connection string the lane context uses.</param>
    /// <param name="exemptRole">The exempt role the tenant context's model declares: an unquoted
    /// lowercase PostgreSQL role name.</param>
    /// <param name="cancellationToken">Cancels the open and the check.</param>
    /// <returns>A task that completes when the login has passed.</returns>
    /// <exception cref="ArgumentException"><paramref name="laneConnection"/> is blank or
    /// malformed, or <paramref name="exemptRole"/> is not an unquoted lowercase role name other
    /// than <c>public</c>, <c>none</c> or a <c>pg_</c> role.</exception>
    /// <exception cref="InvalidOperationException">Verification detects a violation; each names
    /// the login or role and the rule.</exception>
    /// <exception cref="PostgresException">PostgreSQL refused an operation.</exception>
    /// <exception cref="NpgsqlException">The server could not be reached, or the connection to it
    /// failed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static async Task VerifyLaneAsync(
        string laneConnection,
        string exemptRole,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(laneConnection);
        TenantRlsModelBuilderExtensions.ValidateRole(exemptRole, nameof(exemptRole));

        await using var connection = new NpgsqlConnection(laneConnection);
        await connection.OpenAsync(cancellationToken);
        await VerifyLaneSessionAsync(connection, exemptRole, cancellationToken);
    }

    /// <summary>Verifies the login's side of a tenantless lane on a connection from the lane
    /// login's data source.</summary>
    /// <remarks>The checks are those of
    /// <see cref="VerifyLaneAsync(string, string, CancellationToken)"/>. It opens one connection
    /// from the data source and closes it before it returns, and it never disposes the data source.
    /// It checks the role that connection runs as; a pool may have used the connection
    /// before.</remarks>
    /// <param name="laneDataSource">The data source that connects as the lane's login.</param>
    /// <param name="exemptRole">The exempt role the tenant context's model declares: an unquoted
    /// lowercase PostgreSQL role name.</param>
    /// <param name="cancellationToken">Cancels the open and the check.</param>
    /// <returns>A task that completes when the login has passed.</returns>
    /// <exception cref="ArgumentException"><paramref name="exemptRole"/> is not an unquoted
    /// lowercase role name other than <c>public</c>, <c>none</c> or a <c>pg_</c> role.</exception>
    /// <exception cref="InvalidOperationException">Verification detects a violation; each names
    /// the login or role and the rule.</exception>
    /// <exception cref="PostgresException">PostgreSQL refused an operation.</exception>
    /// <exception cref="NpgsqlException">The server could not be reached, or the connection to it
    /// failed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public static async Task VerifyLaneAsync(
        NpgsqlDataSource laneDataSource,
        string exemptRole,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(laneDataSource);
        TenantRlsModelBuilderExtensions.ValidateRole(exemptRole, nameof(exemptRole));

        await using var connection = await laneDataSource.OpenConnectionAsync(cancellationToken);
        await VerifyLaneSessionAsync(connection, exemptRole, cancellationToken);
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
        var targets = TenantRlsModelBuilderExtensions.Targets(context.Model);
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

    private static async Task<IReadOnlyList<TenantRlsTable>> VerifySessionAsync(
        NpgsqlConnection connection,
        IReadOnlyList<PolicyTarget> targets,
        CancellationToken cancellationToken
    )
    {
        var (violations, verified) = await CheckSessionAsync(
            connection,
            targets,
            cancellationToken
        );
        if (violations.Count > 0)
            throw new InvalidOperationException(
                "PostgreSQL tenant row security verification failed:"
                    + string.Concat(violations.Select(violation => "\n- " + violation))
            );

        return verified;
    }

    // The violations before they become the text of one refusal, so that tests compare the list.
    internal static async Task<(
        IReadOnlyList<string> Violations,
        IReadOnlyList<TenantRlsTable> Verified
    )> CheckSessionAsync(
        NpgsqlConnection connection,
        IReadOnlyList<PolicyTarget> targets,
        CancellationToken cancellationToken
    ) => RlsRules.Apply(await ReadFactsAsync(connection, targets, cancellationToken));

    private static async Task VerifyLaneSessionAsync(
        NpgsqlConnection connection,
        string exemptRole,
        CancellationToken cancellationToken
    )
    {
        var violations = await CheckLaneSessionAsync(connection, exemptRole, cancellationToken);
        if (violations.Count > 0)
            throw new InvalidOperationException(
                "PostgreSQL row security lane verification failed:"
                    + string.Concat(violations.Select(violation => "\n- " + violation))
            );
    }

    internal static async Task<IReadOnlyList<string>> CheckLaneSessionAsync(
        NpgsqlConnection connection,
        string exemptRole,
        CancellationToken cancellationToken
    )
    {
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
        NpgsqlConnection connection,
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
                searchPath = (string[])(await command.ExecuteScalarAsync(cancellationToken))!;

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

            await transaction.RollbackAsync(cancellationToken);
        }

        await ReadExpectedAsync(connection, tables, cancellationToken);
        return new(login, tables);
    }

    private static async Task<NpgsqlTransaction> BeginCatalogReadAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken
    )
    {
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

    // The read-only verification transaction refuses CREATE, even for temporary tables. In a
    // separate transaction that is always rolled back, create the policy ApplyAsync deploys on a
    // temporary copy of each policy column and let PostgreSQL deparse it, under the same search
    // path and quoting as the deployed policies. Deparse output then compares exactly, whatever
    // grouping, casts and quoting a server version adds.
    private static async Task ReadExpectedAsync(
        NpgsqlConnection connection,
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
                    TenantRlsModelBuilderExtensions.CreatePolicy(
                        table,
                        TenantRlsModelBuilderExtensions.Predicate(
                            target.Column,
                            target.Setting,
                            target.ColumnType
                        )
                    )
                );
            if (RlsRules.ExemptPolicy(facts) is not null)
                sql.AppendLine(TenantRlsModelBuilderExtensions.CreateExemptPolicy(table, "PUBLIC"));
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
                command.Parameters.AddWithValue("probes", names);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var rendered =
                        reader.GetString(1) == TenantRlsModelBuilderExtensions.ExemptPolicy
                            ? expectedExempt
                            : expected;
                    rendered[reader.GetInt32(0) - 1] = reader.GetString(2);
                }
            }

            // Nothing the probe created survives: rolling back drops the temporary tables. On
            // failure, disposing the transaction rolls it back instead.
            await transaction.RollbackAsync(cancellationToken);
        }

        for (int index = 0; index < probes.Length; index++)
            tables[probes[index]] = tables[probes[index]] with
            {
                Expected = new(expected[index], expectedExempt[index]),
            };
    }

    private static async Task<RlsFacts.Login> ReadLoginAsync(
        NpgsqlTransaction transaction,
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
        NpgsqlTransaction transaction,
        string[] searchPath,
        PolicyTarget target,
        CancellationToken cancellationToken
    )
    {
        string[] schemas = target.Schema is { } schema ? [schema] : searchPath;
        uint oid;
        RlsFacts.Relation relation;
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
                return null;

            oid = reader.GetFieldValue<uint>(0);
            relation = new(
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
        }

        // A refused relation's policies are not read: pg_get_expr waits for a lock on the
        // relation, which would replace the reason with a timeout.
        if (!relation.IsTable || relation.IsInHierarchy)
            return relation;

        return relation with
        {
            Policies = await ReadPoliciesAsync(transaction, oid, cancellationToken),
        };
    }

    private static async Task<IReadOnlyList<RlsFacts.Policy>> ReadPoliciesAsync(
        NpgsqlTransaction transaction,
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
            transaction.Connection,
            transaction
        );
        command.Parameters.Add(
            new NpgsqlParameter("relation", NpgsqlDbType.Oid) { Value = relation }
        );
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var policies = new List<RlsFacts.Policy>();
        while (await reader.ReadAsync(cancellationToken))
            policies.Add(
                new(
                    Name: reader.GetString(0),
                    IsPermissive: reader.GetBoolean(2),
                    IsPermissiveForAll: reader.GetBoolean(6),
                    IsPermissiveForAllToPublic: reader.GetBoolean(1),
                    Roles: reader.GetFieldValue<string[]>(7),
                    Using: reader.IsDBNull(3) ? null : reader.GetString(3),
                    WithCheck: reader.IsDBNull(4) ? null : reader.GetString(4),
                    HasUnexpectedOperator: reader.GetBoolean(5)
                )
            );

        return policies;
    }
}
