using Gloaming.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Gloaming.Samples.Messaging.Rendering;

public sealed class RenderDbContext(DbContextOptions<RenderDbContext> options) : DbContext(options)
{
    // The inbox is not in the EF model: the initial migration creates it from the storage DDL.
    public static StorageTable Inbox { get; } = new("rendering", "incoming_work");

    public static void Configure(DbContextOptionsBuilder options, string connection) =>
        options.UseNpgsql(connection, postgres =>
            postgres.MigrationsHistoryTable("__EFMigrationsHistory", "rendering")
        );

    public static RenderDbContext Create(string connection)
    {
        var options = new DbContextOptionsBuilder<RenderDbContext>();
        Configure(options, connection);
        return new(options.Options);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var job = modelBuilder.Entity<RenderJob>();
        job.ToTable("jobs", "rendering", table =>
            table.HasCheckConstraint("ck_job_pages", "\"Pages\" > 0")
        );
        job.HasKey(row => row.ExportRequestId);
        job.Property(row => row.ExportRequestId).ValueGeneratedNever();
    }
}

public sealed class RenderDesignTimeFactory : IDesignTimeDbContextFactory<RenderDbContext>
{
    public RenderDbContext CreateDbContext(string[] args) =>
        RenderDbContext.Create("Host=localhost;Database=not-opened;Username=not-used");
}
