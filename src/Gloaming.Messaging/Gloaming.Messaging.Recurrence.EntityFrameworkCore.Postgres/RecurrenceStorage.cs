using Gloaming.Messaging.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

internal sealed class RecurrenceStorage
{
    internal string Table { get; }

    // The finite-intent model is checked by the finite operations and their own save guard, which
    // AddPostgresRecurrence registers.
    internal RecurrenceStorage(DbContext database)
    {
        var entity = database.Model.FindEntityType(typeof(RecurringIntentRecord));
        if (
            entity?.FindAnnotation(PostgresRecurrenceConfiguration.Capability)?.Value is not true
            || entity.GetTableName() is not { } table
            || entity.GetSchema() is not { } schema
        )
            throw new InvalidOperationException(
                "ConfigurePostgresRecurrence must map the provided generation record."
            );

        PostgresRecurrenceConfiguration.Identifier(schema, nameof(schema));
        PostgresRecurrenceConfiguration.Identifier(table, nameof(table));

        ProvidedTable.RequireMapping<RecurringIntentRecord>(
            database,
            nameof(PostgresRecurrenceConfiguration.ConfigurePostgresRecurrence),
            model => model.ConfigurePostgresRecurrence(schema, table)
        );

        if (entity.GetDeclaredQueryFilters().Count != 0)
            throw new InvalidOperationException("Recurrence generations accept no query filters.");

        // Npgsql's quoting function, as every PostgreSQL package uses.
        using var identifiers = new NpgsqlCommandBuilder();
        Table = identifiers.QuoteIdentifier(schema) + "." + identifiers.QuoteIdentifier(table);
    }
}
