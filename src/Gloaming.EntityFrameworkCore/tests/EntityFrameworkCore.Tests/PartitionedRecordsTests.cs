using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore.Tests;

public sealed class PartitionedRecordsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void RequireKeyRejectsAMissingKey(string? value)
    {
        var failure = Assert.ThrowsAny<ArgumentException>(() =>
            PartitionedRecords.RequireKey(value!, "key")
        );
        Assert.Equal("key", failure.ParamName);
    }

    [Fact]
    public void RequireKeyAcceptsTheBoundAndRejectsOneMore()
    {
        PartitionedRecords.RequireKey(new string('k', PartitionedRecords.MaxKeyLength), "key");

        var failure = Assert.Throws<ArgumentException>(() =>
            PartitionedRecords.RequireKey(
                new string('k', PartitionedRecords.MaxKeyLength + 1),
                "key"
            )
        );
        Assert.Equal("key", failure.ParamName);
        Assert.StartsWith("Storage keys must not exceed 200 characters.", failure.Message);
    }

    [Theory]
    [InlineData(EntityState.Modified)]
    [InlineData(EntityState.Deleted)]
    public void TrackedChangesToARetainedRecordAreRejected(EntityState state)
    {
        using var database = Context();
        database.Entry(new Retained { Id = 1, Partition = "alpha" }).State = state;

        var failure = Assert.Throws<InvalidOperationException>(() => Validate(database, "alpha"));
        Assert.Equal("Retained records are immutable.", failure.Message);
    }

    [Fact]
    public void AnInsertIntoAnotherPartitionIsRejected()
    {
        using var database = Context();
        database.Add(new Retained { Id = 1, Partition = "alpha" });
        database.Add(new Retained { Id = 2, Partition = "beta" });

        var failure = Assert.Throws<InvalidOperationException>(() => Validate(database, "alpha"));
        Assert.Equal("The record belongs to another partition.", failure.Message);
    }

    [Fact]
    public void ThePartitionIsResolvedOnceAndOnlyForInserts()
    {
        using var database = Context();
        database.Attach(new Retained { Id = 1, Partition = "beta" });
        int resolutions = 0;
        PartitionedRecords.ValidateTracked<Retained>(
            database,
            record => record.Partition,
            () => throw new InvalidOperationException("No insert needs the partition.")
        );

        database.Add(new Retained { Id = 2, Partition = "alpha" });
        database.Add(new Retained { Id = 3, Partition = "alpha" });
        PartitionedRecords.ValidateTracked<Retained>(
            database,
            record => record.Partition,
            () =>
            {
                resolutions++;
                return "alpha";
            }
        );
        Assert.Equal(1, resolutions);
    }

    [Fact]
    public void AnInvalidAdmittedPartitionIsRejected()
    {
        using var database = Context();
        database.Add(new Retained { Id = 1, Partition = "alpha" });

        var failure = Assert.Throws<ArgumentException>(() => Validate(database, " "));
        Assert.Equal("partitionKey", failure.ParamName);
    }

    private static void Validate(DbContext database, string partition) =>
        PartitionedRecords.ValidateTracked<Retained>(
            database,
            record => record.Partition,
            () => partition
        );

    private static RecordsContext Context() =>
        new(
            new DbContextOptionsBuilder<RecordsContext>()
                .UseNpgsql("Host=unused;Database=unused;Username=unused")
                .Options
        );

    private sealed class Retained
    {
        public int Id { get; set; }
        public string Partition { get; set; } = "";
    }

    private sealed class RecordsContext(DbContextOptions<RecordsContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Retained>().HasKey(record => record.Id);
    }
}
