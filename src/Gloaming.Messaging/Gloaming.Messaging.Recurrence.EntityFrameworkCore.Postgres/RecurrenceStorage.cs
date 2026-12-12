using System.Transactions;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

internal sealed class RecurrenceStorage
{
    internal string Table { get; }

    internal RecurrenceStorage(DbContext database)
    {
        _ = new PostgresDueIntents<DbContext>(database);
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

        FixedTable.Require(
            database,
            typeof(RecurringIntentRecord),
            nameof(PostgresRecurrenceConfiguration.ConfigurePostgresRecurrence),
            model => model.ConfigurePostgresRecurrence(schema, table),
            tenant: null
        );

        // The finite operations constructed above already reject DueIntentRecord filters.
        if (
            entity.GetDeclaredQueryFilters().Count != 0
            || database
                .Model.FindEntityType(
                    typeof(Gloaming.Messaging.EntityFrameworkCore.OutboxMessageRecord)
                )!
                .GetDeclaredQueryFilters()
                .Count != 0
        )
            throw new InvalidOperationException(
                "Recurrence generations and the outbox they release into accept no query filters."
            );

        Table = database.GetService<ISqlGenerationHelper>().DelimitIdentifier(table, schema);
    }

    internal static IDbContextTransaction Transaction(DbContext database)
    {
        if (
            database.Database.CurrentTransaction is not { } transaction
            || transaction.GetDbTransaction().Connection is null
            || transaction.GetDbTransaction().IsolationLevel
                != System.Data.IsolationLevel.ReadCommitted
            || System.Transactions.Transaction.Current is not null
            || database.Database.GetEnlistedTransaction() is not null
        )
            throw new InvalidOperationException(
                "Use the original active native PostgreSQL ReadCommitted transaction."
            );

        return transaction;
    }
}
