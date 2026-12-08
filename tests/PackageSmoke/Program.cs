using System.Reflection;
using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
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
    var services = new ServiceCollection();
    services.AddDbContext<SmokeDatabase>(
        (provider, options) =>
            options
                .UseNpgsql(connectionString)
                .ConfigureGloamingCapabilities<SmokeDatabase>(provider)
    );
    services.AddOutboxValidation<SmokeDatabase>();
    services.AddPostgresOutbox<SmokeDatabase>();
    await using var provider = services.BuildServiceProvider(
        new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
    );

    var messageId = Guid.NewGuid();
    await using (var scope = provider.CreateAsyncScope())
    {
        var database = scope.ServiceProvider.GetRequiredService<SmokeDatabase>();
        await database.Database.EnsureCreatedAsync();
        await using var transaction = await database.Database.BeginTransactionAsync();
        scope
            .ServiceProvider.GetRequiredService<IOutbox<SmokeDatabase>>()
            .Enqueue(
                new OutgoingMessage(
                    messageId,
                    "smoke",
                    "package.smoked",
                    1,
                    JsonSerializer.SerializeToElement(new { amount = 7 })
                )
            );
        await database.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    await using (var scope = provider.CreateAsyncScope())
    {
        var stored = await scope
            .ServiceProvider.GetRequiredService<SmokeDatabase>()
            .Set<OutboxMessageRecord>()
            .SingleAsync();
        Check(
            stored.MessageId == messageId && stored.Payload.GetProperty("amount").GetInt32() == 7,
            "The outbox message did not round-trip through PostgreSQL."
        );
    }

    Console.WriteLine(
        $"PASS package smoke: {assemblies.Length} Gloaming assemblies; DI composition; PostgreSQL outbox round trip"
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

sealed class SmokeDatabase(DbContextOptions<SmokeDatabase> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model) =>
        model.ConfigurePostgresOutbox("package_smoke", "outbox");
}
