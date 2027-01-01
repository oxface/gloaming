using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Auditing.TestSupport;

// A consumer that keeps the names of the package's README, so that the README's SQL runs as written.
public sealed class RemovalDatabase(
    DbContextOptions<RemovalDatabase> options,
    TestDatabase provider
) : DbContext(options)
{
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddAuditSaveGuard<RemovalDatabase>()
        .BuildServiceProvider();

    public static async Task<string> CreateAsync(
        TestDatabase provider,
        CancellationToken cancellationToken
    )
    {
        string connection = await provider.CreateDatabaseAsync(cancellationToken);
        await using var database = Open(provider, connection);
        await database.Database.EnsureCreatedAsync(cancellationToken);
        return connection;
    }

    // Stores one entry for each time.
    public static async Task StoreAsync(
        TestDatabase provider,
        string connection,
        IEnumerable<DateTimeOffset> times,
        CancellationToken cancellationToken
    )
    {
        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        var audit = new EfAudit<RemovalDatabase>(database);
        foreach (var time in times)
            audit.Stage(AuditConsumer.Entry(occurredAt: time));

        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // The stored times, the oldest first.
    public static async Task<DateTimeOffset[]> TimesAsync(
        TestDatabase provider,
        string connection,
        CancellationToken cancellationToken
    )
    {
        await using var database = Open(provider, connection);
        var times = await database
            .Set<AuditRecord>()
            .Select(row => row.OccurredAt)
            .ToArrayAsync(cancellationToken);
        return [.. times.Order()];
    }

    // Runs the README's statement once and returns the number of deleted rows.
    public static async Task<int> RemoveAsync(
        TestDatabase provider,
        string connection,
        string sql,
        DateTimeOffset before,
        CancellationToken cancellationToken
    )
    {
        await using var session = provider.Connect(connection);
        await session.OpenAsync(cancellationToken);
        await using var command = session.CreateCommand();
        command.CommandText = sql;
        var cutoff = command.CreateParameter();
        cutoff.ParameterName = "before";
        cutoff.Value = before;
        command.Parameters.Add(cutoff);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        provider.MapJson(modelBuilder.ConfigureAudit("operations").Property(row => row.Details));

    private static RemovalDatabase Open(TestDatabase provider, string connection) =>
        new(
            provider
                .Use(new DbContextOptionsBuilder<RemovalDatabase>(), connection)
                .UseGloamingSaveCoordinator<RemovalDatabase>(Capabilities)
                .Options,
            provider
        );
}
