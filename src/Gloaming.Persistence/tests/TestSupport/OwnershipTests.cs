using System.Linq.Expressions;
using Gloaming.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using GuidOwnershipConsumer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Persistence.TestSupport;

// Ownership registration and the tenant guard on this database's model conventions; no database
// is opened. Each database suite derives it once.
public abstract class OwnershipTests(TestDatabase provider)
{
    private static readonly Guid Alpha = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Beta = Guid.Parse("22222222-2222-2222-2222-222222222222");

    [Fact]
    public void OwnershipRegistration_WithoutATenant_ConfiguresTheOwnerColumnAndFilter()
    {
        using var context = new GuidConsumerContext(Options(), null);
        IEntityType account = context.Model.FindEntityType(typeof(AccountReference))!;
        IProperty owner = account.FindProperty(nameof(AccountReference.WorkspaceKey))!;
        Assert.Equal(0, context.KeyReads);
        Assert.False(owner.IsNullable);
        Assert.True(owner.IsConcurrencyToken);
        Assert.Equal(ValueGenerated.Never, owner.ValueGenerated);
        Assert.Equal(PropertySaveBehavior.Save, owner.GetBeforeSaveBehavior());
        Assert.Equal(
            ["Archived", "IsolationBoundary"],
            account.GetDeclaredQueryFilters().Select(filter => filter.Key).Order().ToArray()
        );
    }

    [Theory]
    [InlineData(EntityState.Added)]
    [InlineData(EntityState.Modified)]
    [InlineData(EntityState.Deleted)]
    public void ForeignOwner_AsCurrentAndOriginalValue_IsRejected(EntityState state)
    {
        using var context = new GuidConsumerContext(Options(), Alpha);
        AccountReference row = Row(Beta);
        context.Entry(row).State = state;
        var failure = Assert.Throws<TenantOwnershipException>(() =>
            context.ValidateDetectedTenantChanges()
        );
        Assert.Equal(TenantOwnershipFailure.ForeignOwner, failure.Reason);
        Assert.Equal(nameof(AccountReference.WorkspaceKey), failure.PropertyName);
        Assert.Equal(typeof(AccountReference).FullName, failure.EntityTypeName);
        Assert.Equal(Beta, row.WorkspaceKey);
    }

    // A rejected save changes nothing, so the same context can repeat it, as in native EF: the
    // guard rejects the foreign owner again, and accepts once the row is fixed.
    [Fact]
    public void RejectedOwner_CorrectedOnTheSameContext_PassesTheSaveGuard()
    {
        using var context = new GuidConsumerContext(Options(), Alpha);
        AccountReference row = Row(Beta);
        context.Accounts.Add(row);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var failure = Assert.Throws<TenantOwnershipException>(() =>
                context.ValidateDetectedTenantChanges()
            );
            Assert.Equal(TenantOwnershipFailure.ForeignOwner, failure.Reason);
        }

        row.WorkspaceKey = Alpha;
        context.ValidateDetectedTenantChanges();
        Assert.Equal(EntityState.Added, context.Entry(row).State);
    }

    // With automatic detection off the guard reads the states the tracker holds. A removal is
    // Deleted without detection, and its changed owner is still rejected; an undetected edit is
    // left Unchanged until the consumer detects it.
    [Theory]
    [InlineData(EntityState.Modified)]
    [InlineData(EntityState.Deleted)]
    public void OwnershipChange_OnAModifiedOrDeletedEntry_IsRejected(EntityState state)
    {
        using var context = new GuidConsumerContext(Options(), Alpha);
        AccountReference row = Row(Alpha);
        context.Attach(row);
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        row.WorkspaceKey = Beta;
        if (state == EntityState.Deleted)
            context.Remove(row);
        else
        {
            context.ValidateDetectedTenantChanges();
            Assert.Equal(EntityState.Unchanged, context.Entry(row).State);
            context.ChangeTracker.DetectChanges();
        }

        var failure = Assert.Throws<TenantOwnershipException>(() =>
            context.ValidateDetectedTenantChanges()
        );
        Assert.Equal(TenantOwnershipFailure.OwnershipChanged, failure.Reason);
        Assert.Equal(state, context.Entry(row).State);
        Assert.False(context.ChangeTracker.AutoDetectChangesEnabled);
    }

    [Theory]
    [InlineData(EntityState.Modified)]
    [InlineData(EntityState.Deleted)]
    public void ForeignOriginalOwner_ForgedOnACurrentTenantRow_IsRejected(EntityState state)
    {
        using var context = new GuidConsumerContext(Options(), Alpha);
        AccountReference row = Row(Alpha);
        context.Entry(row).State = state;
        context.Entry(row).Property(item => item.WorkspaceKey).OriginalValue = Beta;
        var failure = Assert.Throws<TenantOwnershipException>(() =>
            context.ValidateDetectedTenantChanges()
        );
        Assert.Equal(TenantOwnershipFailure.OwnershipChanged, failure.Reason);
    }

    [Fact]
    public void OperationTenant_ForGlobalOnlyOrUnchangedEntries_IsNotRead()
    {
        using var context = new GuidConsumerContext(Options(), null);
        context.Attach(Row(Alpha));
        context.Lookups.Add(new GlobalLookup { Id = Guid.NewGuid(), Label = "global" });
        // Without a workspace the context's tenant member throws, so resolving it would fail.
        context.ValidateDetectedTenantChanges();
        Assert.Equal(0, context.KeyReads);
    }

    [Fact]
    public void OperationTenant_ForSeveralProtectedWrites_IsReadOnce()
    {
        using var context = new GuidConsumerContext(Options(), Alpha);
        context.Accounts.AddRange(Row(Alpha), Row(Alpha));
        context.ValidateDetectedTenantChanges();
        Assert.Equal(1, context.KeyReads);
    }

    // The guard reads the member the filter compares, not a second source: a context whose
    // filter reads its workspace accepts rows of that workspace and rejects rows of another
    // member's value, even a member a registration could once have named instead.
    [Fact]
    public void OperationTenant_ForTheSaveGuard_IsReadFromTheFiltersMember()
    {
        using var context = new SecondSourceContext(Options(), Alpha, Beta);
        context.Accounts.Add(Row(Alpha));
        context.ValidateDetectedTenantChanges();

        context.Accounts.Add(Row(Beta));
        var failure = Assert.Throws<TenantOwnershipException>(() =>
            context.ValidateDetectedTenantChanges()
        );
        Assert.Equal(TenantOwnershipFailure.ForeignOwner, failure.Reason);
        Assert.Equal(0, context.OtherReads);
    }

    // Each ownership property is checked against its own filter's member, with its own key type.
    [Fact]
    public void OwnersOfDifferentKeyTypes_InOneContext_AreEachCheckedAgainstTheirOwnFilter()
    {
        using var context = new MixedKeyContext(Options(), Alpha);
        context.Accounts.Add(Row(Alpha));
        context.Notes.Add(new Note { Id = 1, Organization = "alpha" });
        context.ValidateDetectedTenantChanges();

        context.Notes.Add(new Note { Id = 2, Organization = "beta" });
        Assert.Equal(
            TenantOwnershipFailure.ForeignOwner,
            Assert
                .Throws<TenantOwnershipException>(() => context.ValidateDetectedTenantChanges())
                .Reason
        );
    }

    [Fact]
    public void OperationTenant_WhenNull_IsRejectedAsInvalidConfiguration()
    {
        using var context = new MixedKeyContext(Options(), Alpha, organization: null);
        context.Notes.Add(new Note { Id = 1, Organization = "alpha" });
        var failure = Assert.Throws<TenantOwnershipException>(() =>
            context.ValidateDetectedTenantChanges()
        );
        Assert.Equal(TenantOwnershipFailure.InvalidConfiguration, failure.Reason);
        Assert.Contains("The required operation tenant is null.", failure.Message);
    }

    // A context saving with another context's model (native UseModel) does not declare the
    // member that model's filter reads, so the guard refuses rather than read the tenant.
    [Fact]
    public void SavingContext_WithoutTheFilteredMember_IsRejectedAsInvalidConfiguration()
    {
        IModel model;
        using (var declaring = new SecondSourceContext(Options(), Alpha, Beta))
            model = declaring.Model;
        using var context = new ForeignModelContext(
            new DbContextOptionsBuilder(Options()).UseModel(model).Options
        );
        context.Set<AccountReference>().Add(Row(Alpha));
        var failure = Assert.Throws<TenantOwnershipException>(() =>
            context.ValidateDetectedTenantChanges()
        );
        Assert.Equal(TenantOwnershipFailure.InvalidConfiguration, failure.Reason);
        Assert.Equal(
            $"Tenant ownership validation failed for '{typeof(AccountReference).FullName}': "
                + "The saving context does not declare the member the ownership filter reads.",
            failure.Message
        );
    }

    [Fact]
    public void FailureReasonValues_AsDeclared_StartAtOneAndReserveZero()
    {
        Assert.Equal(
            [1, 2, 3, 4],
            Enum.GetValues<TenantOwnershipFailure>().Select(reason => (int)reason)
        );
        Assert.False(Enum.IsDefined((TenantOwnershipFailure)0));
    }

    [Fact]
    public void OwnershipConcurrencyToken_WhenDisabled_IsRejectedByTheSaveGuard()
    {
        using var context = new DisabledTokenContext(Options(), Alpha);
        AssertInvalidWrite(context);
    }

    // The guard validates every owned entity type of the model at the context's first save.
    [Fact]
    public void MisconfiguredOwnership_OnAnEntityTheSaveDoesNotWrite_IsRejectedByTheSaveGuard()
    {
        using var context = new DisabledTokenContext(Options(), Alpha);
        context.Lookups.Add(new GlobalLookup { Id = Guid.NewGuid(), Label = "global" });
        var failure = Assert.Throws<TenantOwnershipException>(() =>
            context.ValidateDetectedTenantChanges()
        );
        Assert.Equal(TenantOwnershipFailure.InvalidConfiguration, failure.Reason);
        Assert.Equal(typeof(AccountReference).FullName, failure.EntityTypeName);
    }

    [Fact]
    public void NamedOwnershipFilter_WhenReplaced_IsRejectedByTheSaveGuard()
    {
        using var context = new ReplacedFilterContext(Options(), Alpha);
        AssertInvalidWrite(context);
    }

    [Fact]
    public void ViewMapping_OfAnOwnedEntity_IsRejectedByTheSaveGuard()
    {
        using var context = new ViewContext(Options(), Alpha);
        AssertInvalidWrite(context);
    }

    [Fact]
    public void KeyExpression_CapturingAConstant_IsRejectedWhenTheModelIsBuilt()
    {
        using var context = new CapturedKeyContext(Options(), Alpha);
        var failure = Assert.Throws<TenantOwnershipException>(() => context.Model);
        Assert.Equal(TenantOwnershipFailure.InvalidConfiguration, failure.Reason);
    }

    [Fact]
    public void OwnershipRegistration_Repeated_IsRejectedWhenTheModelIsBuilt()
    {
        using var context = new DuplicateOwnershipContext(Options(), Alpha);
        var failure = Assert.Throws<TenantOwnershipException>(() => context.Model);
        Assert.Equal(TenantOwnershipFailure.InvalidConfiguration, failure.Reason);
    }

    [Fact]
    public void OwnerValueConverter_OnAnOwnedEntity_IsRejectedByTheSaveGuard()
    {
        using var context = new ConvertedOwnerContext(Options(), Alpha);
        AssertInvalidWrite(context);
    }

    [Fact]
    public void SharedTableMapping_OfAnOwnedEntity_IsRejectedWhenTheModelIsBuilt()
    {
        using var context = new SharedTableContext(Options(), Alpha);
        var failure = Assert.Throws<TenantOwnershipException>(() => context.Model);
        Assert.Equal(TenantOwnershipFailure.InvalidConfiguration, failure.Reason);
    }

    [Fact]
    public void SuppliedOwner_IgnoredOnInsert_IsRejectedByTheSaveGuard()
    {
        using var context = new IgnoredOwnerContext(Options(), Alpha);
        AssertInvalidWrite(context);
    }

    // The context-parameter overload configures ownership outside OnModelCreating, here in a
    // native model customizer, and binds the filter to each querying context.
    [Fact]
    public void CustomizedModel_CachedAcrossContexts_FiltersByEachQueryingContext()
    {
        using var first = new CustomizedContext(CustomizedOptions(), Alpha);
        using var second = new CustomizedContext(CustomizedOptions(), Beta);
        Assert.Same(first.Model, second.Model);

        string alphaQuery = first.Accounts.ToQueryString();
        string betaQuery = second.Accounts.ToQueryString();

        Assert.Contains(Alpha.ToString(), alphaQuery, StringComparison.Ordinal);
        Assert.DoesNotContain(Beta.ToString(), alphaQuery, StringComparison.Ordinal);
        Assert.Contains(Beta.ToString(), betaQuery, StringComparison.Ordinal);
        Assert.DoesNotContain(Alpha.ToString(), betaQuery, StringComparison.Ordinal);
        // The filter compares the owner column in this database's SQL.
        Assert.Contains(provider.Quote("WorkspaceKey"), alphaQuery, StringComparison.Ordinal);
        TestContext.Current.TestOutputHelper?.WriteLine(alphaQuery);
    }

    [Fact]
    public void CustomizedOwnership_AtTheSaveGuard_AcceptsTheOwnerAndRejectsOthers()
    {
        using var context = new CustomizedContext(CustomizedOptions(), Beta);
        context.Accounts.Add(Row(Beta));
        context.ValidateDetectedTenantChanges();

        context.Accounts.Add(Row(Alpha));
        var failure = Assert.Throws<TenantOwnershipException>(() =>
            context.ValidateDetectedTenantChanges()
        );
        Assert.Equal(TenantOwnershipFailure.ForeignOwner, failure.Reason);
        Assert.Equal(
            ["IsolationBoundary"],
            context
                .Model.FindEntityType(typeof(AccountReference))!
                .GetDeclaredQueryFilters()
                .Select(filter => filter.Key)
        );
    }

    [Fact]
    public void ContextKeyExpression_ReadingNoContextMember_IsRejected()
    {
        using var context = new CustomizedContext(CustomizedOptions(), Alpha);
        Guid captured = Alpha;

        AssertRejectedKey(context, _ => captured);
        AssertRejectedKey(context, selected => Guid.Parse(selected.Workspace.ToString()));
    }

    [Fact]
    public void OwnershipContextArgument_WhenNull_IsRejected()
    {
        var entity = new ModelBuilder().Entity<AccountReference>();
        var failure = Assert.Throws<ArgumentNullException>(() =>
            entity.HasTenantOwnership(
                row => row.WorkspaceKey,
                (CustomizedContext)null!,
                selected => selected.Workspace,
                "IsolationBoundary"
            )
        );
        Assert.Equal("context", failure.ParamName);
    }

    // EF writes the context member annotation into the consumer's snapshots and designers. A
    // member declared on a generic base context names the type arguments by their full names,
    // without an assembly name or version, and still tells instantiations apart.
    [Fact]
    public void ContextMember_OnAGenericBase_IsNamedWithoutAssemblyVersions()
    {
        const string declaringType =
            "Gloaming.Persistence.TestSupport.OwnershipTests+ModuleContext`1";
        const string marker = "Gloaming.Persistence.TestSupport.OwnershipTests+Marker";
        using var plain = new MarkerModuleContext(Options(), Alpha);
        using var nested = new NestedModuleContext(Options(), Alpha);

        Assert.Equal($"{declaringType}[{marker}]|Partition", ContextMember(plain));
        Assert.Equal(
            $"{declaringType}[System.Collections.Generic.Dictionary`2[System.String,"
                + $"System.Collections.Generic.List`1[{marker}][,]]]|Partition",
            ContextMember(nested)
        );

        nested.Accounts.Add(Row(Alpha));
        nested.ValidateDetectedTenantChanges();
    }

    private static string? ContextMember(DbContext context) =>
        context
            .Model.FindEntityType(typeof(AccountReference))!
            .FindAnnotation("Gloaming:TenantContextMember")
            ?.Value as string;

    private static void AssertRejectedKey(
        CustomizedContext context,
        Expression<Func<CustomizedContext, Guid>> requiredTenant
    )
    {
        var entity = new ModelBuilder().Entity<AccountReference>();
        entity.ToTable("accounts");
        entity.Property(row => row.WorkspaceKey);
        var failure = Assert.Throws<TenantOwnershipException>(() =>
            entity.HasTenantOwnership(
                row => row.WorkspaceKey,
                context,
                requiredTenant,
                "IsolationBoundary"
            )
        );
        Assert.Equal(TenantOwnershipFailure.InvalidConfiguration, failure.Reason);
        Assert.EndsWith(
            "The key expression must read a member of the DbContext instance.",
            failure.Message,
            StringComparison.Ordinal
        );
    }

    private static void AssertInvalidWrite(GuidConsumerContext context)
    {
        context.Accounts.Add(Row(Alpha));
        var failure = Assert.Throws<TenantOwnershipException>(() =>
            context.ValidateDetectedTenantChanges()
        );
        Assert.Equal(TenantOwnershipFailure.InvalidConfiguration, failure.Reason);
    }

    private static AccountReference Row(Guid workspace) =>
        new()
        {
            Id = Guid.NewGuid(),
            WorkspaceKey = workspace,
            Label = "original",
        };

    private DbContextOptions Options() => ModelOnlySave.Options(provider);

    private DbContextOptions CustomizedOptions() =>
        new DbContextOptionsBuilder(Options())
            .ReplaceService<IModelCustomizer, OwnershipCustomizer>()
            .ConfigureGloamingCapabilities<CustomizedContext>(CustomizedCapabilities)
            .Options;

    // The save coordinator runs the guard for the customized context, resolving its workspace.
    private static readonly ServiceProvider CustomizedCapabilities = new ServiceCollection()
        .AddTenantOwnershipValidation<CustomizedContext>()
        .BuildServiceProvider();

    private sealed class CustomizedContext(DbContextOptions options, Guid workspace)
        : DbContext(options)
    {
        public DbSet<AccountReference> Accounts => Set<AccountReference>();
        public Guid Workspace => workspace;
    }

    private sealed class OwnershipCustomizer(ModelCustomizerDependencies dependencies)
        : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            var account = modelBuilder.Entity<AccountReference>();
            account.ToTable("accounts", "custom_workspace");
            account.HasKey(row => row.Id);
            account.Property(row => row.Id).ValueGeneratedNever();
            account.Property(row => row.Label).IsRequired();
            account.HasTenantOwnership(
                row => row.WorkspaceKey,
                (CustomizedContext)context,
                selected => selected.Workspace,
                "IsolationBoundary"
            );
        }
    }

    private sealed class Marker;

    private abstract class ModuleContext<TMarker>(DbContextOptions options, Guid partition)
        : DbContext(options)
    {
        public DbSet<AccountReference> Accounts => Set<AccountReference>();
        public Guid Partition => partition;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var account = modelBuilder.Entity<AccountReference>();
            account.ToTable("accounts", "custom_workspace");
            account.HasKey(row => row.Id);
            account.Property(row => row.Id).ValueGeneratedNever();
            account.HasTenantOwnership(row => row.WorkspaceKey, () => Partition, "Partition");
        }
    }

    private sealed class MarkerModuleContext(DbContextOptions options, Guid partition)
        : ModuleContext<Marker>(options, partition);

    private sealed class NestedModuleContext(DbContextOptions options, Guid partition)
        : ModuleContext<Dictionary<string, List<Marker>[,]>>(options, partition)
    {
        private static readonly ServiceProvider Capabilities = new ServiceCollection()
            .AddTenantOwnershipValidation<NestedModuleContext>()
            .BuildServiceProvider();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.ConfigureGloamingCapabilities<NestedModuleContext>(Capabilities);
    }

    // The filter reads the workspace; a registration taking the tenant as a delegate could have
    // named Other instead, which the guard must never read.
    private sealed class SecondSourceContext(DbContextOptions options, Guid workspace, Guid other)
        : DbContext(options)
    {
        private static readonly ServiceProvider Capabilities = new ServiceCollection()
            .AddTenantOwnershipValidation<SecondSourceContext>()
            .BuildServiceProvider();

        public DbSet<AccountReference> Accounts => Set<AccountReference>();

        public int OtherReads { get; private set; }

        public Guid Other
        {
            get
            {
                OtherReads++;
                return other;
            }
        }

        private Guid Workspace => workspace;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.ConfigureGloamingCapabilities<SecondSourceContext>(Capabilities);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var account = modelBuilder.Entity<AccountReference>();
            account.ToTable("accounts", "custom_workspace");
            account.HasKey(row => row.Id);
            account.Property(row => row.Id).ValueGeneratedNever();
            account.HasTenantOwnership(row => row.WorkspaceKey, () => Workspace, "Workspace");
        }
    }

    // Declares no ownership itself; it saves with another context's model.
    private sealed class ForeignModelContext(DbContextOptions options) : DbContext(options)
    {
        private static readonly ServiceProvider Capabilities = new ServiceCollection()
            .AddTenantOwnershipValidation<ForeignModelContext>()
            .BuildServiceProvider();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.ConfigureGloamingCapabilities<ForeignModelContext>(Capabilities);
    }

    // A Guid-owned and a string-owned entity in one context, each with its own private member.
    private sealed class MixedKeyContext(
        DbContextOptions options,
        Guid workspace,
        string? organization = "alpha"
    ) : DbContext(options)
    {
        private static readonly ServiceProvider Capabilities = new ServiceCollection()
            .AddTenantOwnershipValidation<MixedKeyContext>()
            .BuildServiceProvider();

        private readonly string? _organization = organization;

        public DbSet<AccountReference> Accounts => Set<AccountReference>();

        public DbSet<Note> Notes => Set<Note>();

        private Guid Workspace => workspace;

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.ConfigureGloamingCapabilities<MixedKeyContext>(Capabilities);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var account = modelBuilder.Entity<AccountReference>();
            account.ToTable("accounts", "custom_workspace");
            account.HasKey(row => row.Id);
            account.Property(row => row.Id).ValueGeneratedNever();
            account.HasTenantOwnership(row => row.WorkspaceKey, () => Workspace, "Workspace");
            var note = modelBuilder.Entity<Note>();
            note.ToTable("notes", "custom_workspace");
            note.HasKey(row => row.Id);
            note.Property(row => row.Id).ValueGeneratedNever();
            note.HasTenantOwnership(row => row.Organization, () => _organization!, "Organization");
        }
    }

    private sealed class Note
    {
        public int Id { get; set; }

        public required string Organization { get; set; }
    }

    private sealed class DisabledTokenContext(DbContextOptions options, Guid workspace)
        : GuidConsumerContext(options, workspace)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder
                .Entity<AccountReference>()
                .Property(row => row.WorkspaceKey)
                .IsConcurrencyToken(false);
        }
    }

    private sealed class ReplacedFilterContext(DbContextOptions options, Guid workspace)
        : GuidConsumerContext(options, workspace)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder
                .Entity<AccountReference>()
                .HasQueryFilter("IsolationBoundary", row => true);
        }
    }

    private sealed class ViewContext(DbContextOptions options, Guid workspace)
        : GuidConsumerContext(options, workspace)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<AccountReference>().ToView("accounts_view", "custom_workspace");
        }
    }

    private sealed class CapturedKeyContext(DbContextOptions options, Guid workspace)
        : GuidConsumerContext(options, workspace)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            Guid captured = workspace;
            modelBuilder
                .Entity<AccountReference>()
                .HasTenantOwnership(row => row.WorkspaceKey, () => captured, "IsolationBoundary");
        }
    }

    private sealed class DuplicateOwnershipContext(DbContextOptions options, Guid workspace)
        : GuidConsumerContext(options, workspace)
    {
        private Guid Selected => workspace;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder
                .Entity<AccountReference>()
                .HasTenantOwnership(row => row.WorkspaceKey, () => Selected, "SecondScope");
        }
    }

    private sealed class ConvertedOwnerContext(DbContextOptions options, Guid workspace)
        : GuidConsumerContext(options, workspace)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder
                .Entity<AccountReference>()
                .Property(row => row.WorkspaceKey)
                .HasConversion<string>();
        }
    }

    private sealed class SharedTableContext(DbContextOptions options, Guid workspace)
        : GuidConsumerContext(options, workspace)
    {
        private Guid Selected => workspace;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<GlobalLookup>().ToTable("shared");
            var account = modelBuilder.Entity<AccountReference>().ToTable("shared");
            account.HasTenantOwnership(
                row => row.WorkspaceKey,
                () => Selected,
                "IsolationBoundary"
            );
        }
    }

    private sealed class IgnoredOwnerContext(DbContextOptions options, Guid workspace)
        : GuidConsumerContext(options, workspace)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder
                .Entity<AccountReference>()
                .Property(row => row.WorkspaceKey)
                .Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        }
    }
}
