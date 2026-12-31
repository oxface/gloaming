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

        Assert.Throws<ArgumentException>("key", () =>
            PartitionedRecords.RequireKey(
                new string('k', PartitionedRecords.MaxKeyLength + 1),
                "key"
            )
        );
    }

    // Code points, so the theory data stays printable: NUL, a tab, a line feed and the highest below
    // the space.
    [Theory]
    [InlineData(0x00)]
    [InlineData(0x09)]
    [InlineData(0x0A)]
    [InlineData(0x1F)]
    public void StorageKey_WithACharacterBelowTheSpace_IsRejectedAtEveryPosition(int codePoint)
    {
        char refused = (char)codePoint;

        foreach (string key in new[] { $"{refused}key", $"k{refused}ey", $"key{refused}" })
            Assert.Throws<ArgumentException>("key", () =>
                PartitionedRecords.RequireKey(key, "key")
            );
    }

    // Code points again: half a pair is not well-formed theory data.
    [Theory]
    [InlineData(0xD83D)]
    [InlineData(0xDE00)]
    public void StorageKey_WithAnUnpairedSurrogate_IsRejectedAtEveryPosition(int codePoint)
    {
        char refused = (char)codePoint;
        PartitionedRecords.RequireKey("key\uD83D\uDE00", "key");

        foreach (string key in new[] { $"{refused}key", $"k{refused}ey", $"key{refused}" })
            Assert.Throws<ArgumentException>("key", () =>
                PartitionedRecords.RequireKey(key, "key")
            );
    }

    [Fact]
    public void StorageKey_WithATrailingSpace_IsRejectedWhileOtherSpacesAreAccepted()
    {
        PartitionedRecords.RequireKey(" storage key", "key");

        Assert.Throws<ArgumentException>("key", () => PartitionedRecords.RequireKey("key ", "key"));
    }

    [Theory]
    [InlineData(EntityState.Modified)]
    [InlineData(EntityState.Deleted)]
    public void PartitionedRecord_ModifiedOrDeleted_IsRejected(EntityState state)
    {
        using var database = Context();
        database.Entry(new Retained { Id = 1, PartitionKey = "alpha" }).State = state;

        Assert.Throws<InvalidOperationException>(() => Validate(database, "alpha"));
    }

    [Fact]
    public void Insert_IntoAnotherPartition_IsRejected()
    {
        using var database = Context();
        database.Add(new Retained { Id = 1, PartitionKey = "alpha" });
        Validate(database, "alpha");

        database.Add(new Retained { Id = 2, PartitionKey = "beta" });
        Assert.Throws<InvalidOperationException>(() => Validate(database, "alpha"));
    }

    // A factory with the wrong lifetime is the likely cause when a store wrote the record.
    [Fact]
    public void Refusal_OfAnotherPartition_NamesTheScopedContextFactoryAndNoKey()
    {
        using var database = Context();
        database.Add(new Retained { Id = 1, PartitionKey = "record-key" });

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            Validate(database, "admitted-key")
        );

        Assert.Contains("context factory", refusal.Message);
        Assert.Contains("scoped", refusal.Message);
        Assert.DoesNotContain("record-key", refusal.Message);
        Assert.DoesNotContain("admitted-key", refusal.Message);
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
    public void PartitionSelector_OnASecondRegistrationForOneContext_IsRefusedNamingTheContext()
    {
        var services = new ServiceCollection();
        services.AddPartitionedRecordsSaveGuard<RecordsContext>(_ => "alpha");
        var registered = services.ToArray();

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            services.AddPartitionedRecordsSaveGuard<RecordsContext>(_ => "beta")
        );

        Assert.Contains(typeof(RecordsContext).FullName!, refusal.Message);
        Assert.Equal(registered, services);
    }

    [Fact]
    public void PartitionCheck_OverMixedEntityTypes_AppliesOnlyToPartitionedRecords()
    {
        using var database = Context();
        database.Entry(new Unpartitioned { Id = 1 }).State = EntityState.Modified;
        database.Add(new Retained { Id = 1, PartitionKey = "alpha" });
        Validate(database, "alpha");

        database.Add(new OtherRetained { Id = 1, PartitionKey = "beta" });
        Assert.Throws<InvalidOperationException>(() => Validate(database, "alpha"));
    }

    [Theory]
    [InlineData(' ', 1)]
    [InlineData('p', PartitionedRecords.MaxKeyLength + 1)]
    public void AdmittedPartition_BlankOrOneOverTheLimit_IsRejected(char character, int length)
    {
        string admitted = new(character, length);
        using var database = Context();
        database.Add(new Retained { Id = 1, PartitionKey = "alpha" });

        var failure = Assert.Throws<ArgumentException>(() => Validate(database, admitted));
        Assert.Equal("partitionKey", failure.ParamName);
    }

    private static void Validate(DbContext database, string partition) =>
        Guard(_ => partition).Run((RecordsContext)database);

    // The guard AddPartitionedRecordsSaveGuard registers, run as the save coordinator would.
    private static ISaveCapability<RecordsContext> Guard(Func<RecordsContext, string> partition)
    {
        var services = new ServiceCollection().AddPartitionedRecordsSaveGuard(partition);
        var guard = Assert.IsAssignableFrom<ISaveCapability<RecordsContext>>(
            Assert
                .Single(services, item =>
                    item.ServiceType == typeof(ISaveCapability<RecordsContext>)
                )
                .ImplementationInstance
        );
        Assert.Equal("partitioned-records", guard.Key);
        Assert.Equal(SaveCapabilityPhase.Validate, guard.Phase);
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
