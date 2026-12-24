using Npgsql;

namespace Gloaming.Samples.Wholesale.Sales.RowSecurity;

/// <summary>One privilege a restricted login holds on one table: table-wide when no columns
/// are named, otherwise on the named columns only. <paramref name="Table"/> is
/// <c>schema.table</c>.</summary>
public sealed record TableGrant(string Table, string Privilege, params string[] Columns);

/// <summary>Wholesale's one source for restricted runtime logins. Finite setup creates a login
/// with its declared grants in the caller's transaction; every host verifies its own login before
/// it starts. This is disposable-demo provisioning, not role management: an existing role is
/// never altered and passwords are never rotated.</summary>
public static class RuntimeLogin
{
    private static readonly string[] TablePrivileges =
    [
        "SELECT",
        "INSERT",
        "UPDATE",
        "DELETE",
        "TRUNCATE",
        "REFERENCES",
        "TRIGGER",
        "MAINTAIN",
    ];

    /// <summary>Creates the connection string's login without superuser, BYPASSRLS,
    /// role-creation, database-creation, replication or inherited rights, then grants schema
    /// usage and the declared privileges. Fails when the role already exists.</summary>
    public static async Task CreateAsync(
        NpgsqlConnection setup,
        NpgsqlTransaction transaction,
        string runtimeConnection,
        IReadOnlyCollection<TableGrant> grants,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(grants);

        var runtime = new NpgsqlConnectionStringBuilder(runtimeConnection);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtime.Username);
        ArgumentException.ThrowIfNullOrEmpty(runtime.Password);

        // PostgreSQL quotes the identifier and the password literal.
        string create;
        await using (
            var format = new NpgsqlCommand(
                "SELECT format('CREATE ROLE %I LOGIN PASSWORD %L NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION NOINHERIT', @role, @password)",
                setup,
                transaction
            )
        )
        {
            format.Parameters.AddWithValue("role", runtime.Username);
            format.Parameters.AddWithValue("password", runtime.Password);
            create = (string)(await format.ExecuteScalarAsync(cancellationToken))!;
        }

        using var identifiers = new NpgsqlCommandBuilder();
        string role = identifiers.QuoteIdentifier(runtime.Username);
        var statements = new List<string> { create };
        foreach (string schema in grants.Select(grant => Split(grant.Table).Schema).Distinct())
            statements.Add(
                $"GRANT USAGE ON SCHEMA {identifiers.QuoteIdentifier(schema)} TO {role}"
            );

        foreach (var grant in grants)
        {
            if (!TablePrivileges.Contains(grant.Privilege, StringComparer.Ordinal))
                throw new ArgumentException($"Unknown table privilege {grant.Privilege}.");

            var (schema, table) = Split(grant.Table);
            string columns =
                grant.Columns.Length == 0
                    ? ""
                    : $" ({string.Join(", ", grant.Columns.Select(identifiers.QuoteIdentifier))})";
            statements.Add(
                $"GRANT {grant.Privilege}{columns} ON {identifiers.QuoteIdentifier(schema)}.{identifiers.QuoteIdentifier(table)} TO {role}"
            );
        }

        await using var command = new NpgsqlCommand(
            string.Join(";\n", statements),
            setup,
            transaction
        );
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Checks that the connection's login is restricted and holds exactly its declared
    /// table and column privileges, with USAGE on the schemas of those tables and on no other but
    /// <c>public</c>, which PostgreSQL grants to every role. It refuses a grant option on a schema,
    /// table or column, any sequence privilege, ownership of the database, a schema or a relation,
    /// and CREATE on the database or a schema. Row security policies are verified
    /// separately.</summary>
    public static async Task VerifyAsync(
        string runtimeConnection,
        IReadOnlyCollection<TableGrant> grants,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeConnection);
        ArgumentNullException.ThrowIfNull(grants);

        // One row per privilege and column; a table-wide privilege has no column.
        (string Table, string Privilege, string? Column)[] declared =
        [
            .. grants.SelectMany(grant =>
                grant.Columns.Length == 0
                    ? [(grant.Table, grant.Privilege, (string?)null)]
                    : grant.Columns.Select(column =>
                        (grant.Table, grant.Privilege, (string?)column)
                    )
            ),
        ];

        await using var connection = new NpgsqlConnection(runtimeConnection);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(Problems, connection);
        command.Parameters.AddWithValue("tables", declared.Select(entry => entry.Table).ToArray());
        command.Parameters.AddWithValue(
            "privileges",
            declared.Select(entry => entry.Privilege).ToArray()
        );
        command.Parameters.AddWithValue(
            "columns",
            declared.Select(entry => entry.Column).ToArray()
        );
        var problems = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                problems.Add(reader.GetString(0));

        if (problems.Count > 0)
            throw new InvalidOperationException(
                $"The {new NpgsqlConnectionStringBuilder(runtimeConnection).Username} login is not restricted to its declared privileges: {string.Join("; ", problems)}."
            );
    }

    private static (string Schema, string Table) Split(string table)
    {
        string[] parts = table.Split('.');
        if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException($"Name the table as schema.table: {table}.");

        return (parts[0], parts[1]);
    }

    // Every row names one difference between the login's effective rights and its declaration.
    private const string Problems = """
        WITH login AS (
            SELECT r.oid, r.rolsuper, r.rolbypassrls, r.rolcreaterole, r.rolcreatedb,
                r.rolreplication
            FROM pg_roles r WHERE r.rolname = current_user
        ),
        declared AS (
            SELECT d.relation, to_regclass(d.relation) AS relid, d.privilege, d.attname
            FROM unnest(@tables::text[], @privileges::text[], @columns::text[])
                AS d(relation, privilege, attname)
        ),
        relations AS (
            SELECT c.oid, c.relkind, c.relowner, c.relnamespace,
                format('%I.%I', n.nspname, c.relname) AS name
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
                AND c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S')
        ),
        table_privileges(privilege) AS (VALUES ('SELECT'), ('INSERT'), ('UPDATE'), ('DELETE'),
            ('TRUNCATE'), ('REFERENCES'), ('TRIGGER'), ('MAINTAIN')),
        column_privileges(privilege) AS (VALUES ('SELECT'), ('INSERT'), ('UPDATE'), ('REFERENCES'))
        SELECT problem FROM (
            SELECT 'session user differs from current user' FROM login
                WHERE session_user <> current_user
            UNION ALL SELECT 'superuser' FROM login WHERE rolsuper
            UNION ALL SELECT 'BYPASSRLS' FROM login WHERE rolbypassrls
            UNION ALL SELECT 'CREATEROLE' FROM login WHERE rolcreaterole
            UNION ALL SELECT 'CREATEDB' FROM login WHERE rolcreatedb
            UNION ALL SELECT 'REPLICATION' FROM login WHERE rolreplication
            UNION ALL SELECT format('member of %I', g.rolname)
                FROM login JOIN pg_auth_members m ON m.member = login.oid
                JOIN pg_roles g ON g.oid = m.roleid
            UNION ALL SELECT 'owns or may create in the database'
                FROM login, pg_database d WHERE d.datname = current_database()
                    AND (pg_has_role(login.oid, d.datdba, 'MEMBER')
                        OR has_database_privilege(login.oid, d.oid, 'CREATE'))
            UNION ALL SELECT format('owns or may create in schema %I', n.nspname)
                FROM login, pg_namespace n
                WHERE n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
                    AND (pg_has_role(login.oid, n.nspowner, 'MEMBER')
                        OR has_schema_privilege(login.oid, n.oid, 'CREATE'))
            UNION ALL SELECT 'missing ' || d.relation FROM declared d WHERE d.relid IS NULL
            UNION ALL SELECT format('missing %s (%I)', d.relation, d.attname)
                FROM declared d WHERE d.relid IS NOT NULL AND d.attname IS NOT NULL
                    AND NOT EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = d.relid
                        AND a.attname = d.attname AND a.attnum > 0 AND NOT a.attisdropped)
            UNION ALL SELECT format('no USAGE on schema %I', n.nspname)
                FROM login, pg_namespace n
                WHERE n.oid IN (SELECT r.relnamespace FROM relations r JOIN declared d ON d.relid = r.oid)
                    AND NOT has_schema_privilege(login.oid, n.oid, 'USAGE')
            -- PostgreSQL grants every role USAGE on public and on its own catalog schemas.
            UNION ALL SELECT format('holds USAGE on schema %I', n.nspname)
                FROM login, pg_namespace n
                WHERE n.nspname NOT IN ('public', 'information_schema') AND n.nspname !~ '^pg_'
                    AND n.oid NOT IN (SELECT r.relnamespace FROM relations r JOIN declared d ON d.relid = r.oid)
                    AND has_schema_privilege(login.oid, n.oid, 'USAGE')
            UNION ALL SELECT format('holds a grant option on schema %I', n.nspname)
                FROM login, pg_namespace n
                WHERE has_schema_privilege(login.oid, n.oid, 'USAGE WITH GRANT OPTION')
            UNION ALL SELECT 'owns ' || r.name
                FROM login, relations r WHERE pg_has_role(login.oid, r.relowner, 'MEMBER')
            UNION ALL SELECT 'holds privileges on sequence ' || r.name
                FROM login, relations r WHERE r.relkind = 'S'
                    AND has_sequence_privilege(login.oid, r.oid, 'USAGE,SELECT,UPDATE')
            UNION ALL SELECT 'holds a grant option on ' || r.name
                FROM login, relations r WHERE r.relkind <> 'S'
                    AND (has_table_privilege(login.oid, r.oid, 'SELECT WITH GRANT OPTION,INSERT WITH GRANT OPTION,UPDATE WITH GRANT OPTION,DELETE WITH GRANT OPTION,TRUNCATE WITH GRANT OPTION,REFERENCES WITH GRANT OPTION,TRIGGER WITH GRANT OPTION,MAINTAIN WITH GRANT OPTION')
                        OR has_any_column_privilege(login.oid, r.oid, 'SELECT WITH GRANT OPTION,INSERT WITH GRANT OPTION,UPDATE WITH GRANT OPTION,REFERENCES WITH GRANT OPTION'))
            UNION ALL SELECT format('%s %s on %s', CASE WHEN t.held THEN 'holds' ELSE 'lacks' END,
                    t.privilege, t.name)
                FROM (
                    SELECT r.name, p.privilege,
                        has_table_privilege(login.oid, r.oid, p.privilege) AS held,
                        EXISTS (SELECT 1 FROM declared d WHERE d.relid = r.oid
                            AND d.privilege = p.privilege AND d.attname IS NULL) AS expected
                    FROM login, relations r, table_privileges p WHERE r.relkind <> 'S'
                ) t
                WHERE t.held <> t.expected
            UNION ALL SELECT format('%s %s on %s (%I)', CASE WHEN c.held THEN 'holds' ELSE 'lacks' END,
                    c.privilege, c.name, c.attname)
                FROM (
                    SELECT r.name, a.attname, p.privilege,
                        has_column_privilege(login.oid, r.oid, a.attnum, p.privilege) AS held,
                        EXISTS (SELECT 1 FROM declared d WHERE d.relid = r.oid
                            AND d.privilege = p.privilege
                            AND (d.attname IS NULL OR d.attname = a.attname)) AS expected
                    FROM login, relations r
                    JOIN pg_attribute a ON a.attrelid = r.oid AND a.attnum > 0 AND NOT a.attisdropped
                    CROSS JOIN column_privileges p
                    WHERE r.relkind <> 'S'
                ) c
                WHERE c.held <> c.expected
        ) AS problems(problem)
        ORDER BY problem
        """;
}
