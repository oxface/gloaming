namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

/// <summary>The generation table's DDL, for a migration the consumer owns.</summary>
public static class PostgresRecurrenceSchema
{
    /// <summary>The DDL of one generation table.</summary>
    /// <param name="table">The generation table.</param>
    /// <returns>One CREATE TABLE statement.</returns>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public static string CreateRecurringIntentTableSql(StorageTable table) => $"""
        CREATE TABLE {RecurrenceStorage.Quote(table)} (
            scope_key character varying(256) COLLATE "C" NOT NULL,
            schedule_id uuid NOT NULL,
            generation_id uuid NOT NULL,
            definition text NOT NULL,
            progress text NOT NULL,
            state integer NOT NULL,
            PRIMARY KEY (scope_key, schedule_id, generation_id),
            CONSTRAINT ck_recurrence_state CHECK (state IN (1, 2, 3))
        );
        """;
}
