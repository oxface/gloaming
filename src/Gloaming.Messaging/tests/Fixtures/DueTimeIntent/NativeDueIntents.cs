global using DueIntent = Gloaming.Messaging.EntityFrameworkCore.Postgres.DueIntentRecord;
global using IntentState = Gloaming.Messaging.EntityFrameworkCore.Postgres.DueIntentState;
global using Suppression = Gloaming.Messaging.EntityFrameworkCore.Postgres.DueIntentSuppression;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.Postgres;
using Microsoft.EntityFrameworkCore;

[assembly: InternalsVisibleTo("MessagingDueIntentsPostgres.IntegrationTests")]

namespace Gloaming.Messaging.DueTimeProof;

// Test composition helpers delegate all occurrence mechanics to the public library, which also
// checks the transaction and the instant on every call.
internal static class NativeDueIntents
{
    // Each module's outbox table, in the schema of its due-intent table.
    internal const string OutboxName = "outgoing";

    internal static void Map(ModelBuilder model, string schema) =>
        model.ConfigurePostgresDueIntents(schema);

    internal static StorageTable OutboxTable(string schema) => new(schema, OutboxName);

    // Release enqueues into the outbox in the same schema as the context's occurrences.
    internal static PostgresDueIntents<T> Intents<T>(T database)
        where T : DbContext =>
        new(
            database,
            new PostgresOutbox<T>(
                OutboxTable(database.Model.FindEntityType(typeof(DueIntent))!.GetSchema()!)
            )
        );

    internal static void Stage(
        DbContext database,
        string scope,
        Guid schedule,
        Guid occurrence,
        DateTimeOffset due,
        OutgoingMessage message
    ) => Intents(database).Stage(new(scope, schedule, occurrence), due, message);

    internal static Task<Suppression> SuppressAsync(
        DbContext database,
        string scope,
        Guid schedule,
        Guid occurrence,
        CancellationToken token
    ) => Intents(database).SuppressAsync(new(scope, schedule, occurrence), token);

    internal static async Task<Guid[]> ReleaseAsync<T>(
        T database,
        string scope,
        DateTimeOffset cutoff,
        int maximum,
        CancellationToken token
    )
        where T : DbContext =>
        (await Intents(database).ReleaseAsync(scope, cutoff, maximum, token)).ToArray();
}

// The generation a module staged; a receiver compares it with its current state.
internal sealed record DuePayload(Guid SourceId, Guid OccurrenceId);

internal static class Payloads
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static OutgoingMessage Create(
        string scope,
        string route,
        Guid source,
        Guid occurrence
    ) =>
        OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            route,
            route,
            1,
            new DuePayload(source, occurrence),
            Json,
            scope
        );
}
