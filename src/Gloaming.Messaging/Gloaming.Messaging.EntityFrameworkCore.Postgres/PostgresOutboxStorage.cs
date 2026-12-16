using System.Data.Common;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

// Outbox-specific native model/command support. The context supplies the mapped table name and
// command timeout; operations run on the caller's transaction or connection. Publication never
// holds this storage's transaction.
internal sealed class PostgresOutboxStorage
{
    private readonly DbContext database;
    private readonly int timeout;
    internal string Table { get; }

    internal PostgresOutboxStorage(DbContext database)
    {
        ValidateModel(database);
        this.database = database;
        timeout = PostgresCommands.Timeout(database);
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
        ProvidedTable.RequireMapping<OutboxMessageRecord>(
            database,
            nameof(PostgresOutboxModelExtensions.ConfigurePostgresOutbox),
            model => model.ConfigurePostgresOutbox(schema, name),
            nameof(OutboxMessageRecord.TenantKey)
        );
    }

    // Retention and diagnostics still own their transactions on the context.
    internal void RequireFreshContext(string operation)
    {
        if (
            database.Database.CurrentTransaction is not null
            || Transaction.Current is not null
            || database.Database.GetEnlistedTransaction() is not null
            || database.ChangeTracker.HasChanges()
        )
            throw new InvalidOperationException(
                $"{operation} require an independent context without a producer, enlisted or ambient transaction or pending business changes."
            );
        if (database.ChangeTracker.Entries().Any())
            throw new InvalidOperationException(
                $"{operation} require a fresh context without tracked entities."
            );
    }

    // EF LINQ reads run in the context's own transaction, so the caller's transaction must be it.
    internal void RequireContextTransaction(DbTransaction transaction, string operation)
    {
        PostgresCommands.RequireTransaction(transaction, operation, readCommitted: false);
        if (!ReferenceEquals(database.Database.CurrentTransaction?.GetDbTransaction(), transaction))
            throw new InvalidOperationException(
                $"{operation} read through the context; pass the transaction begun through the context."
            );
    }

    internal DbCommand Command(DbTransaction transaction, string sql) =>
        PostgresCommands.Create(transaction, timeout, sql);

    internal DbCommand Command(IDbContextTransaction transaction, string sql) =>
        Command(transaction.GetDbTransaction(), sql);
}
