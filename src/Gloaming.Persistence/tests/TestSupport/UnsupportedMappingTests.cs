using Gloaming.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using GuidOwnershipConsumer;
using JsonOwnershipConsumer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Persistence.TestSupport;

public abstract class UnsupportedMappingTests(TestDatabase provider)
{
    [Fact]
    public void InheritedOwnershipIsRejected() => AssertRejected(new InheritedContext(Options()));

    [Fact]
    public void SplitEntityOwnershipIsRejected() => AssertRejected(new SplitContext(Options()));

    [Fact]
    public void InlineComplexValueKeepsItsOrdinaryOwnerTableAndOwnershipToken()
    {
        using var context = new ComplexContext(Options());
        var entity = Assert.Single(context.Model.GetEntityTypes());
        Assert.Single(entity.GetComplexProperties());
        Assert.True(entity.FindProperty(nameof(RootRow.Owner))!.IsConcurrencyToken);
        context.Add(new RootRow { Id = Guid.NewGuid() });
        context.ValidateDetectedTenantChanges();
    }

    [Fact]
    public void JsonComplexValueKeepsItsOrdinaryOwnerTableAndOwnershipToken()
    {
        using var context = new JsonComplexContext(Options());
        var entity = context.Model.FindEntityType(typeof(RootRow))!;
        Assert.Single(entity.GetComplexProperties());
        Assert.Equal("json_roots", entity.GetTableName());
        Assert.True(entity.FindProperty(nameof(RootRow.Owner))!.IsConcurrencyToken);
    }

    [Fact]
    public void JsonAndInlineComplexValuesShareTheirOrdinaryOwnerTable()
    {
        using var context = new MixedComplexContext(Options());
        var entity = Assert.Single(context.Model.GetEntityTypes());
        Assert.Equal(2, entity.GetComplexProperties().Count());
        context.Add(new MixedRow { Id = Guid.NewGuid() });
        context.ValidateDetectedTenantChanges();
    }

    [Fact]
    public void OwnedJsonEntityMappingRemainsUnsupported() =>
        AssertRejected(new OwnedJsonContext(Options()));

    [Fact]
    public void JsonModelContainsOnlyOneEntityAndPreservesOwnershipFilters()
    {
        using var context = new JsonDocumentsContext(Options(), "alpha");
        var entity = Assert.Single(context.Model.GetEntityTypes());
        Assert.Equal(3, entity.GetComplexProperties().Count());
        Assert.All(entity.GetComplexProperties(), value =>
            Assert.True(value.ComplexType.IsMappedToJson())
        );
        Assert.Equal(
            ["Archived", "TenantScope"],
            entity.GetDeclaredQueryFilters().Select(x => x.Key).Order().ToArray()
        );
    }

    [Fact]
    public void RootJsonCollectionOnlyChangeTriggersTheOwnershipGuard()
    {
        using var context = new JsonDocumentsContext(Options(), "alpha");
        var row = new JsonDocumentRow
        {
            Id = Guid.NewGuid(),
            Tenant = "beta",
            Defaults = [new("basic", "Basic")],
        };
        context.Attach(row);
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        row.Defaults[0] = row.Defaults[0] with { Label = "Foreign edit" };
        row.Defaults.Add(new("advanced", "Advanced"));
        var error = Assert.Throws<TenantOwnershipException>(() =>
            context.ValidateDetectedTenantChanges()
        );
        Assert.Equal(TenantOwnershipFailure.ForeignOwner, error.Reason);
    }

    [Fact]
    public void InlineComplexValuesCanBeConfiguredAfterOwnershipRegistration()
    {
        using var context = new LateComplexContext(Options());
        context.Add(new RootRow { Id = Guid.NewGuid() });
        context.ValidateDetectedTenantChanges();
    }

    private static void AssertRejected(DbContext context)
    {
        using (context)
        {
            var failure = Assert.Throws<TenantOwnershipException>(() => context.Model);
            Assert.Equal(TenantOwnershipFailure.InvalidConfiguration, failure.Reason);
        }
    }

    private DbContextOptions Options() => ModelOnlySave.Options(provider);

    private abstract class ShapeContext(DbContextOptions options) : DbContext(options)
    {
        private readonly Guid _owner = Guid.Empty;
        internal Guid RequiredOwner => _owner;

        private static readonly ServiceProvider Capabilities = new ServiceCollection()
            .AddTenantOwnershipValidation<ShapeContext, Guid>(context => context.RequiredOwner)
            .BuildServiceProvider();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.ConfigureGloamingCapabilities<ShapeContext>(Capabilities);
    }

    private sealed class InheritedContext(DbContextOptions options) : ShapeContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<DerivedRow>().HasBaseType<BaseRow>();
            modelBuilder.Entity<BaseRow>().HasKey(row => row.Id);
            modelBuilder
                .Entity<BaseRow>()
                .HasTenantOwnership(row => row.Owner, () => RequiredOwner, "Scope");
        }
    }

    private sealed class SplitContext(DbContextOptions options) : ShapeContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var row = modelBuilder.Entity<AccountReference>().ToTable("primary");
            row.SplitToTable("detail", table => table.Property(item => item.Label));
            row.HasTenantOwnership(item => item.WorkspaceKey, () => RequiredOwner, "Scope");
        }
    }

    private sealed class ComplexContext(DbContextOptions options) : ShapeContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var row = modelBuilder.Entity<RootRow>();
            row.ComplexProperty(item => item.Detail);
            row.HasTenantOwnership(item => item.Owner, () => RequiredOwner, "Scope");
        }
    }

    private sealed class JsonComplexContext(DbContextOptions options) : ShapeContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var row = modelBuilder.Entity<RootRow>().ToTable("json_roots");
            row.ComplexProperty(item => item.Detail, detail => detail.ToJson("ContentJson"));
            row.HasTenantOwnership(item => item.Owner, () => RequiredOwner, "Scope");
        }
    }

    private sealed class OwnedJsonContext(DbContextOptions options) : ShapeContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var row = modelBuilder.Entity<RootRow>().ToTable("owned_json");
            row.OwnsOne(item => item.Detail, detail => detail.ToJson("ContentJson"));
            row.HasTenantOwnership(item => item.Owner, () => RequiredOwner, "Scope");
        }
    }

    private sealed class MixedComplexContext(DbContextOptions options) : ShapeContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var row = modelBuilder.Entity<MixedRow>().ToTable("mixed");
            row.ComplexProperty(item => item.Json, detail => detail.ToJson("ContentJson"));
            row.ComplexProperty(item => item.Inline);
            row.HasTenantOwnership(item => item.Owner, () => RequiredOwner, "Scope");
        }
    }

    private sealed class LateComplexContext(DbContextOptions options) : ShapeContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var row = modelBuilder.Entity<RootRow>().ToTable("late");
            row.HasTenantOwnership(item => item.Owner, () => RequiredOwner, "Scope");
            row.ComplexProperty(item => item.Detail);
        }
    }

    private sealed class MixedRow
    {
        public Guid Id { get; set; }
        public Guid Owner { get; set; }
        public DetailValue Json { get; set; } = new();
        public DetailValue Inline { get; set; } = new();
    }

    private class BaseRow
    {
        public Guid Id { get; set; }
        public Guid Owner { get; set; }
    }

    private sealed class DerivedRow : BaseRow
    {
        public int Extra { get; set; }
    }

    private sealed class RootRow
    {
        public Guid Id { get; set; }
        public Guid Owner { get; set; }
        public DetailValue Detail { get; set; } = new();
    }

    private sealed class DetailValue
    {
        public Guid Owner { get; set; }
    }
}
