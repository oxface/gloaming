using System.Reflection;
using System.Text.Json;
using Gloaming.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

// Retained native payloads can name Gloaming CLR types; packages keep a fixed AssemblyVersion.
var assemblies = Directory.GetFiles(AppContext.BaseDirectory, "Gloaming.*.dll");
Check(assemblies.Length > 0, "No Gloaming assemblies were restored.");
foreach (var file in assemblies)
    Check(
        AssemblyName.GetAssemblyName(file).Version == new Version(1, 0, 0, 0),
        $"{Path.GetFileName(file)} changed its AssemblyVersion."
    );

var supplied = Environment.GetEnvironmentVariable("GLOAMING_PACKAGE_TEST_CONNECTION_STRING")
    ?? throw new InvalidOperationException(
        "Set GLOAMING_PACKAGE_TEST_CONNECTION_STRING to a disposable PostgreSQL server with CREATEDB."
    );
var databaseName = "gloaming_package_smoke_" + Guid.NewGuid().ToString("N");
await using var admin = new NpgsqlConnection(
    new NpgsqlConnectionStringBuilder(supplied) { Pooling = false }.ConnectionString
);
await admin.OpenAsync();
await using (var create = new NpgsqlCommand($"CREATE DATABASE {databaseName}", admin))
    await create.ExecuteNonQueryAsync();

try
{
    var connectionString = new NpgsqlConnectionStringBuilder(supplied)
    {
        Database = databaseName,
        Pooling = false,
    }.ConnectionString;
    var table = new StorageTable("package_smoke", "outbox");
    var services = new ServiceCollection();
    services.AddPostgresOutbox<SmokeStore>(table);
    await using var provider = services.BuildServiceProvider(
        new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
    );

    var messageId = Guid.NewGuid();
    JsonElement payload;
    using (var document = JsonDocument.Parse("{\"amount\":7}"))
        payload = JsonAdmission.Admit(document.RootElement, "smoke payload");

    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using (var schema = new NpgsqlCommand("CREATE SCHEMA package_smoke", connection))
        await schema.ExecuteNonQueryAsync();
    await using (
        var ddl = new NpgsqlCommand(PostgresMessagingSchema.CreateOutboxTableSql(table), connection)
    )
        await ddl.ExecuteNonQueryAsync();

    await using (var transaction = await connection.BeginTransactionAsync())
    {
        await using var scope = provider.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<IOutbox<SmokeStore>>()
            .EnqueueAsync(
                transaction,
                new OutgoingMessage(messageId, "smoke", "package.smoked", 1, payload)
            );
        await transaction.CommitAsync();
    }

    await using (
        var read = new NpgsqlCommand(
            "SELECT message_id, (payload ->> 'amount')::int FROM package_smoke.outbox",
            connection
        )
    )
    await using (var reader = await read.ExecuteReaderAsync())
    {
        Check(
            await reader.ReadAsync()
                && reader.GetGuid(0) == messageId
                && reader.GetInt32(1) == 7
                && !await reader.ReadAsync(),
            "The outbox message did not round-trip through PostgreSQL."
        );
    }

    Console.WriteLine(
        $"PASS package smoke: {assemblies.Length} Gloaming assemblies; DI composition; PostgreSQL outbox round trip without EF"
    );
}
finally
{
    await using var drop = new NpgsqlCommand(
        $"DROP DATABASE IF EXISTS {databaseName} WITH (FORCE)",
        admin
    );
    await drop.ExecuteNonQueryAsync();
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

// The outbox registration's store key; the program uses no EF context.
sealed class SmokeStore;
