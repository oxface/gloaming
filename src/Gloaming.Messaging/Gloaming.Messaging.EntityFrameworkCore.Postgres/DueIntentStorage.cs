using System.Data;
using System.Text.Json;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

internal sealed class DueIntentStorage
{
    internal string Table { get; }

    internal DueIntentStorage(DbContext database)
    {
        PostgresOutboxStorage.ValidateModel(database);
        var entity = database.Model.FindEntityType(typeof(DueIntentRecord));
        if (
            entity?.FindAnnotation(PostgresDueIntentConfiguration.Capability)?.Value is not true
            || entity.GetTableName() is not { } table
            || entity.GetSchema() is not { } schema
        )
            throw new InvalidOperationException(
                "ConfigurePostgresDueIntents must map the provided occurrence record."
            );

        PostgresDueIntentConfiguration.ValidateIdentifier(schema, nameof(schema));
        PostgresDueIntentConfiguration.ValidateIdentifier(table, nameof(table));

        FixedTable.Require(
            database,
            typeof(DueIntentRecord),
            nameof(PostgresDueIntentConfiguration.ConfigurePostgresDueIntents),
            model => model.ConfigurePostgresDueIntents(schema, table),
            tenant: null
        );

        // EF composes a filter around the locked batch, so hidden rows would take its slots.
        if (entity.GetDeclaredQueryFilters().Count != 0)
            throw new InvalidOperationException(
                "Remove the query filters declared on DueIntentRecord: release locks a bounded batch before EF filters apply. Select work by scope key and restrict rows with PostgreSQL row-level security."
            );

        Table = database.GetService<ISqlGenerationHelper>().DelimitIdentifier(table, schema);
    }

    internal static IDbContextTransaction RequireTransaction(DbContext database)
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
                "Use the original active native PostgreSQL ReadCommitted transaction; dispose failed operation state."
            );

        return transaction;
    }

    internal static void RequireInstant(DateTimeOffset instant)
    {
        if (instant.Offset != TimeSpan.Zero || instant.Ticks % 10 != 0)
            throw new ArgumentException(
                "Use an explicit UTC instant at PostgreSQL microsecond precision."
            );
    }

    internal static OutgoingMessage Rebuild(DueIntentRecord row)
    {
        ValidateLifecycle(row);
        try
        {
            return row.Message();
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            throw new InvalidDataException("The retained occurrence envelope is invalid.", error);
        }
    }

    // Suppression decides by identity, time and state; it never rebuilds the envelope.
    internal static void ValidateLifecycle(DueIntentRecord row)
    {
        try
        {
            _ = new DueIntentKey(row.ScopeKey, row.ScheduleId, row.OccurrenceId);
            RequireInstant(row.DueAt);
            if (!Enum.IsDefined(row.State))
                throw new ArgumentOutOfRangeException(nameof(row));
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException(
                "The retained occurrence key, time or state is invalid.",
                error
            );
        }
    }

    // The provider reads JSONB before any envelope rule runs; a payload it cannot read fails
    // the whole query, with or without EF's detailed-error wrapper.
    internal static bool Unreadable(Exception error) =>
        error is JsonException || error.InnerException is JsonException;
}
