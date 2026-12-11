using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using Gloaming.EntityFrameworkCore;
using Gloaming.Json;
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

// With that fixed identity, a package that reads a sibling's internals would bind to another
// release's sibling, so its packed dependency on that sibling must be the exact version.
var packageRoot = Metadata("NuGetPackageRoot");
var packageVersion = Metadata("GloamingPackageVersion");
var friendPairs = 0;
foreach (var file in assemblies)
{
    var grantor = Assembly.Load(AssemblyName.GetAssemblyName(file));
    var grantorName = grantor.GetName().Name!;
    foreach (var grant in grantor.GetCustomAttributes<InternalsVisibleToAttribute>())
    {
        var friend = new AssemblyName(grant.AssemblyName).Name!;
        var nuspec = Path.Combine(
            packageRoot,
            friend.ToLowerInvariant(),
            packageVersion.ToLowerInvariant(),
            $"{friend.ToLowerInvariant()}.nuspec"
        );
        Check(File.Exists(nuspec), $"{grantorName} grants internals to unrestored {friend}.");
        var ranges = XDocument
            .Load(nuspec)
            .Descendants()
            .Where(element =>
                element.Name.LocalName == "dependency"
                && (string?)element.Attribute("id") == grantorName
            )
            .Select(element => (string?)element.Attribute("version"))
            .ToArray();
        Check(
            ranges.Length > 0 && ranges.All(range => range == $"[{packageVersion}]"),
            $"{friend} must depend on exactly {grantorName} {packageVersion}, not "
                + $"'{string.Join("', '", ranges)}'."
        );
        friendPairs++;
    }
}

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
    JsonElement payload;
    using (var document = JsonDocument.Parse("{\"amount\":7}"))
        payload = JsonAdmission.Admit(document.RootElement, "smoke payload");

    await using (var scope = provider.CreateAsyncScope())
    {
        var database = scope.ServiceProvider.GetRequiredService<SmokeDatabase>();
        await database.Database.EnsureCreatedAsync();
        await using var transaction = await database.Database.BeginTransactionAsync();
        scope
            .ServiceProvider.GetRequiredService<IOutbox<SmokeDatabase>>()
            .Enqueue(new OutgoingMessage(messageId, "smoke", "package.smoked", 1, payload));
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
        $"PASS package smoke: {assemblies.Length} Gloaming assemblies; {friendPairs} exact friend "
            + "dependencies; DI composition; PostgreSQL outbox round trip"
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

// Build values that PackageSmoke.csproj records in the program's assembly metadata.
static string Metadata(string key)
{
    var value = Assembly
        .GetEntryAssembly()!
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .SingleOrDefault(attribute => attribute.Key == key)
        ?.Value;
    return string.IsNullOrEmpty(value)
        ? throw new InvalidOperationException($"PackageSmoke was built without {key}.")
        : value;
}

sealed class SmokeDatabase(DbContextOptions<SmokeDatabase> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model) =>
        model.ConfigurePostgresOutbox("package_smoke", "outbox");
}
