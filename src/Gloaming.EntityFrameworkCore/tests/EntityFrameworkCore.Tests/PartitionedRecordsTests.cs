using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore.Tests;

public sealed class PartitionedRecordsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void StorageKey_NullOrBlank_IsRejected(string? value)
    {
        var failure = Assert.ThrowsAny<ArgumentException>(() =>
            PartitionedRecords.RequireKey(value!, "key")
        );
        Assert.Equal("key", failure.ParamName);
    }

    [Fact]
    public void StorageKey_AtTheLimitOrOneOver_IsAcceptedOnlyAtTheLimit()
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
    public void PartitionedRecord_ModifiedOrDeleted_IsRejected(EntityState state)
    {
        using var database = Context();
        database.Entry(new Retained { Id = 1, PartitionKey = "alpha" }).State = state;

        var failure = Assert.Throws<InvalidOperationException>(() => Validate(database, "alpha"));
        Assert.Equal("Retained records are immutable.", failure.Message);
    }

    [Fact]
    public void Insert_IntoAnotherPartition_IsRejected()
    {
        using var database = Context();
        database.Add(new Retained { Id = 1, PartitionKey = "alpha" });
        database.Add(new Retained { Id = 2, PartitionKey = "beta" });

        var failure = Assert.Throws<InvalidOperationException>(() => Validate(database, "alpha"));
        Assert.Equal("The record belongs to another partition.", failure.Message);
    }

    [Fact]
    public void PartitionSelector_OnSave_IsCalledOnceAndOnlyWhenTheSaveInserts()
    {
        using var database = Context();
        database.Attach(new Retained { Id = 1, PartitionKey = "beta" });
        int resolutions = 0;
        var guard = Guard(_ =>
        {
            resolutions++;
            return "alpha";
        });
        Guard(_ => throw new InvalidOperationException("No insert needs the partition."))
            .Run(database);

        database.Add(new Retained { Id = 2, PartitionKey = "alpha" });
        database.Add(new Retained { Id = 3, PartitionKey = "alpha" });
        guard.Run(database);
        Assert.Equal(1, resolutions);
    }

    [Fact]
    public void Registration_RepeatedForAContext_KeepsTheFirstSelector()
    {
        using var database = Context();
        database.Add(new Retained { Id = 1, PartitionKey = "alpha" });
        var services = new ServiceCollection()
            .AddPartitionedRecordsValidation<RecordsContext>(_ => "alpha")
            .AddPartitionedRecordsValidation<RecordsContext>(_ => "beta");

        var guard = Assert.IsAssignableFrom<ISaveCapability<RecordsContext>>(
            Assert
                .Single(services, item =>
                    item.ServiceType == typeof(ISaveCapability<RecordsContext>)
                )
                .ImplementationInstance
        );
        guard.Run(database);
    }

    [Fact]
    public void PartitionCheck_OverMixedEntityTypes_AppliesOnlyToPartitionedRecords()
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
    public void AdmittedPartition_WhenBlank_IsRejected()
    {
        using var database = Context();
        database.Add(new Retained { Id = 1, PartitionKey = "alpha" });

        var failure = Assert.Throws<ArgumentException>(() => Validate(database, " "));
        Assert.Equal("partitionKey", failure.ParamName);
    }

    private static void Validate(DbContext database, string partition) =>
        Guard(_ => partition).Run((RecordsContext)database);

    // The guard AddPartitionedRecordsValidation registers, run as the save coordinator would.
    private static ISaveCapability<RecordsContext> Guard(Func<RecordsContext, string> partition)
    {
        var services = new ServiceCollection().AddPartitionedRecordsValidation(partition);
        var guard = Assert.IsAssignableFrom<ISaveCapability<RecordsContext>>(
            Assert
                .Single(services, item =>
                    item.ServiceType == typeof(ISaveCapability<RecordsContext>)
                )
                .ImplementationInstance
        );
        Assert.Equal("partitioned-records", guard.Key);
        Assert.Equal(CapabilityPhase.Validate, guard.Phase);
        return guard;
    }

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
