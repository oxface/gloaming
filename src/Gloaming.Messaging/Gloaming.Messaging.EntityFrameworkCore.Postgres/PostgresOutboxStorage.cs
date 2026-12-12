using System.Data.Common;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

// Outbox-specific native model/command support. Publication never holds this storage's transaction.
internal sealed class PostgresOutboxStorage
{
    private readonly DbContext database;
    internal string Table { get; }

    internal PostgresOutboxStorage(DbContext database)
    {
        ValidateModel(database);
        this.database = database;
        var entity = database.Model.FindEntityType(typeof(OutboxMessageRecord))!;
        Table = database
            .GetService<ISqlGenerationHelper>()
            .DelimitIdentifier(entity.GetTableName()!, entity.GetSchema());
    }

    internal static void ValidateModel(DbContext database)
    {
        if (database.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL")
            throw new InvalidOperationException(
                "This outbox implementation requires native Npgsql EF PostgreSQL."
            );

        var entity = database.Model.FindEntityType(typeof(OutboxMessageRecord));
        if (
            entity?.FindAnnotation(PostgresOutboxModelExtensions.Annotation)?.Value
                is not PostgresOutboxModelExtensions.Provider
            || entity.GetTableName() is not { } name
            || entity.GetSchema() is not { } schema
        )
            throw new InvalidOperationException(
                "ConfigurePostgresOutbox must register the provided record and explicit table/schema."
            );

        // Unlike the occurrence, contribution and recurrence tables, the outbox accepts consumer
        // query filters, including tenant ownership of its tenant key: its native SQL operations
        // ignore them and dead-letter reads respect them.
        FixedTable.Require(
            database,
            typeof(OutboxMessageRecord),
            nameof(PostgresOutboxModelExtensions.ConfigurePostgresOutbox),
            model => model.ConfigurePostgresOutbox(schema, name),
            nameof(OutboxMessageRecord.TenantKey)
        );
    }

    internal void RequireIndependentOperation()
    {
        if (
            database.Database.CurrentTransaction is not null
            || Transaction.Current is not null
            || database.Database.GetEnlistedTransaction() is not null
            || database.ChangeTracker.HasChanges()
        )
            throw new InvalidOperationException(
                "Dispatch requires an independent context without a producer, enlisted or ambient transaction or pending business changes."
            );
    }

    internal void RequireFreshContext(string operation = "Outbox dead-letter operations")
    {
        RequireIndependentOperation();
        if (database.ChangeTracker.Entries().Any())
            throw new InvalidOperationException(
                $"{operation} require a fresh context without tracked entities."
            );
    }

    internal DbCommand Command(IDbContextTransaction transaction, string sql) =>
        PostgresCommands.Create(database, transaction, sql);
}
