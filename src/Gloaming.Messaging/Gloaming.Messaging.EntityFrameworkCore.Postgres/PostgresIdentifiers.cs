using Npgsql;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

// Quotes provided table names with Npgsql's quoting function, as every PostgreSQL package does.
internal static class PostgresIdentifiers
{
    internal static string Quote(string schema, string table)
    {
        using var builder = new NpgsqlCommandBuilder();
        return builder.QuoteIdentifier(schema) + "." + builder.QuoteIdentifier(table);
    }
}
