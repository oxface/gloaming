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
        database.Entry(new Retained { Id = 1, PartitionKey = "alpha" }).State = state;

        var failure = Assert.Throws<InvalidOperationException>(() => Validate(database, "alpha"));
        Assert.Equal("Retained records are immutable.", failure.Message);
    }

    [Fact]
    public void AnInsertIntoAnotherPartitionIsRejected()
    {
        using var database = Context();
        database.Add(new Retained { Id = 1, PartitionKey = "alpha" });
        database.Add(new Retained { Id = 2, PartitionKey = "beta" });

        var failure = Assert.Throws<InvalidOperationException>(() => Validate(database, "alpha"));
        Assert.Equal("The record belongs to another partition.", failure.Message);
    }

    [Fact]
    public void ThePartitionIsResolvedOnceAndOnlyForInserts()
    {
        using var database = Context();
        database.Attach(new Retained { Id = 1, PartitionKey = "beta" });
        int resolutions = 0;
        PartitionedRecords.ValidateTracked(database, () =>
            throw new InvalidOperationException("No insert needs the partition.")
        );

        database.Add(new Retained { Id = 2, PartitionKey = "alpha" });
        database.Add(new Retained { Id = 3, PartitionKey = "alpha" });
        PartitionedRecords.ValidateTracked(database, () =>
        {
            resolutions++;
            return "alpha";
        });
        Assert.Equal(1, resolutions);
    }

    [Fact]
    public void EveryPartitionedRecordTypeIsCheckedAndOtherEntitiesAreNot()
    {
        using var database = Context();
        database.Entry(new Unpartitioned { Id = 1 }).State = EntityState.Modified;
        database.Add(new Retained { Id = 1, PartitionKey = "alpha" });
        Validate(database, "alpha");

        database.Add(new OtherRetained { Id = 1, PartitionKey = "beta" });
        var failure = Assert.Throws<InvalidOperationException>(() => Validate(database, "alpha"));
        Assert.Equal("The record belongs to another partition.", failure.Message);
    }

    [Fact]
    public void AnInvalidAdmittedPartitionIsRejected()
    {
        using var database = Context();
        database.Add(new Retained { Id = 1, PartitionKey = "alpha" });

        var failure = Assert.Throws<ArgumentException>(() => Validate(database, " "));
        Assert.Equal("partitionKey", failure.ParamName);
    }

    private static void Validate(DbContext database, string partition) =>
        PartitionedRecords.ValidateTracked(database, () => partition);

    private static RecordsContext Context() =>
        new(
            new DbContextOptionsBuilder<RecordsContext>()
                .UseNpgsql("Host=unused;Database=unused;Username=unused")
                .Options
        );

    private sealed class Retained : IPartitionedRecord
    {
        public int Id { get; set; }
        public string PartitionKey { get; set; } = "";
    }

    private sealed class OtherRetained : IPartitionedRecord
    {
        public int Id { get; set; }
        public string PartitionKey { get; set; } = "";
    }

    private sealed class Unpartitioned
    {
        public int Id { get; set; }
    }

    private sealed class RecordsContext(DbContextOptions<RecordsContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Retained>().HasKey(record => record.Id);
            modelBuilder.Entity<OtherRetained>().HasKey(record => record.Id);
            modelBuilder.Entity<Unpartitioned>().HasKey(record => record.Id);
        }
    }
}
