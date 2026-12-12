using Npgsql;

namespace Gloaming.Samples.Wholesale.Worker.Broker;

// Queue authority differs by command: enqueue belongs to an operation tenant; delivery scans all
// tenants. The Sales reply policy migration installs these consumer policies.
internal static class SalesOutboxPolicies
{
    internal static async Task<bool> VerifyAsync(
        NpgsqlConnection connection,
        bool requireTenantWrites,
        CancellationToken cancellationToken
    )
    {
        await using var command = new NpgsqlCommand(
            """
            WITH expected(name, operation) AS (VALUES
                ('wholesale_outbox_enqueue', 'a'), ('wholesale_outbox_read', 'r'), ('wholesale_outbox_delivery', 'w'))
            SELECT (NOT @required AND NOT c.relrowsecurity) OR (
                c.relrowsecurity AND c.relforcerowsecurity
                AND NOT EXISTS (SELECT 1 FROM expected e WHERE NOT EXISTS (
                    SELECT 1 FROM pg_policy p WHERE p.polrelid = c.oid AND p.polname = e.name
                        AND p.polcmd::text = e.operation AND p.polpermissive AND p.polroles = ARRAY[0::oid]
                        AND CASE e.operation
                            WHEN 'a' THEN p.polqual IS NULL AND p.polwithcheck IS NOT NULL
                            WHEN 'r' THEN pg_get_expr(p.polqual, c.oid) = 'true' AND p.polwithcheck IS NULL
                            WHEN 'w' THEN pg_get_expr(p.polqual, c.oid) = 'true' AND pg_get_expr(p.polwithcheck, c.oid) = 'true'
                            ELSE false END))
                AND NOT EXISTS (SELECT 1 FROM pg_policy p WHERE p.polrelid = c.oid
                    AND NOT EXISTS (SELECT 1 FROM expected e WHERE e.name = p.polname))
            )
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'sales' AND c.relname = 'outbox_messages' AND c.relkind = 'r'
            """,
            connection
        );
        command.Parameters.AddWithValue("required", requireTenantWrites);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }
}
