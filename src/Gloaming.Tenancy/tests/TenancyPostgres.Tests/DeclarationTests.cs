using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Tenancy.Postgres.Tests;

public sealed class DeclarationTests
{
    [Fact]
    public void RlsSelection_WithoutOwnershipOrRepeated_IsRejected()
    {
        using var probe = new Probe();
        var model = new ModelBuilder();
        var entity = model.Entity<Note>();
        entity.ToTable("notes");
        entity.Property(row => row.Partition);
        Assert.Throws<InvalidOperationException>(() => entity.HasRls());
        probe.Own(entity);
        entity.HasRls();
        Assert.Equal(nameof(Note.Partition), entity.Metadata.FindTenantOwnershipProperty()!.Name);
        Assert.Single(entity.Metadata.GetDeclaredQueryFilters());
        Assert.Throws<InvalidOperationException>(() => entity.HasRls());
    }

    [Theory]
    [InlineData("guid")]
    [InlineData("nullable")]
    [InlineData("generated")]
    [InlineData("guid-to-string")]
    [InlineData("string-to-guid")]
    public void GuidOwnership_SelectedForRls_IsAcceptedOnlyIfRequiredUngeneratedAndUnconverted(
        string shape
    )
    {
        using var probe = new Probe();
        var model = new ModelBuilder();
        var entity = model.Entity<Ledger>();
        entity.ToTable("ledger");
        entity.HasKey(row => row.Id);
        entity.Property(row => row.Owner);
        entity.Property(row => row.MaybeOwner);
        entity.Property(row => row.Text);
        if (shape == "nullable")
            probe.OwnNullableGuid(entity);
        else if (shape == "string-to-guid")
            probe.OwnText(entity).Property(row => row.Text).HasConversion<Guid>();
        else
            probe.OwnGuid(entity);

        if (shape == "generated")
            entity.Property(row => row.Owner).ValueGeneratedOnAdd();
        else if (shape == "guid-to-string")
            entity.Property(row => row.Owner).HasConversion<string>();

        if (shape == "guid")
            Assert.Same(entity, entity.HasRls());
        else
            Assert.Throws<InvalidOperationException>(() => entity.HasRls());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GuidOwnership_OnANonUuidColumn_IsRejectedBeforeConnecting(bool converted)
    {
        await using var operation = new LedgerOperation(
            "Host=127.0.0.1;Port=1;Database=unused",
            LedgerDatabase.Alpha.ToString("D"),
            configure: options =>
            {
                if (converted)
                    options.ReplaceService<IModelCustomizer, StringConvertedOwnerCustomizer>();
                else
                    options.ReplaceService<IModelCustomizer, TextOwnerColumnCustomizer>();
            }
        );
        // Only the model rule refuses here; the save below also lacks a transaction.
        Assert.Throws<InvalidOperationException>(() =>
            TenantRls.CreateApplySql(operation.Database)
        );
        operation.Database.Add(new LedgerEntry { Owner = LedgerDatabase.Alpha });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.Database.SaveChangesAsync(TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            System.Data.ConnectionState.Closed,
            operation.Database.Database.GetDbConnection().State
        );
    }

    // Applied after OnModelCreating, so HasRls has already accepted the Guid declaration.
    private sealed class TextOwnerColumnCustomizer(ModelCustomizerDependencies dependencies)
        : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            modelBuilder.Entity<LedgerEntry>().Property(row => row.Owner).HasColumnType("text");
        }
    }

    private sealed class StringConvertedOwnerCustomizer(ModelCustomizerDependencies dependencies)
        : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            modelBuilder.Entity<LedgerEntry>().Property(row => row.Owner).HasConversion<string>();
        }
    }

    [Fact]
    public async Task BlankPaddedOwnerColumn_OnSave_IsRejectedBeforeConnecting()
    {
        await using var operation = new Operation(
            "Host=127.0.0.1;Port=1;Database=unused",
            ProofDatabase.Alpha,
            configure: options =>
                options.ReplaceService<IModelCustomizer, FixedWidthModelCustomizer>()
        );
        // Only the model rule refuses here; the save below also lacks a transaction.
        Assert.Throws<InvalidOperationException>(() =>
            TenantRls.CreateApplySql(operation.Database)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.Database.SaveChangesAsync(TestContext.Current.CancellationToken)
        );
        Assert.Equal(
            System.Data.ConnectionState.Closed,
            operation.Database.Database.GetDbConnection().State
        );
    }

    private sealed class FixedWidthModelCustomizer(ModelCustomizerDependencies dependencies)
        : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            modelBuilder
                .Entity<Note>()
                .Property(row => row.Partition)
                .HasColumnType("character(256)");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("role")]
    [InlineData("app.Bad")]
    [InlineData("app.x'; SELECT 1")]
    public void SettingName_ThatIsUnsupported_IsRejectedAtDeclaration(string setting)
    {
        var model = new ModelBuilder();
        Assert.Equal(
            "settingName",
            Assert.Throws<ArgumentException>(() => model.HasRlsSetting(setting)).ParamName
        );
        Assert.Null(model.Model.FindAnnotation("Gloaming:PostgresTenantRlsSetting"));
    }

    // The registration installs the tenant interceptor and the save coordinator on the options EF's
    // DI builds, once each, even when the options also call UseRls.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RlsRegistration_WithOrWithoutUseRls_InstallsOneInterceptorOfEachKind(
        bool explicitCall
    )
    {
        var services = new ServiceCollection();
        services.AddPostgresTenantRls<UndeclaredDatabase>();
        services.AddDbContext<UndeclaredDatabase>(
            (provider, options) =>
            {
                options.UseNpgsql("Host=unused;Database=unused");
                if (explicitCall)
                    options.UseRls<UndeclaredDatabase>(provider);
            }
        );
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();

        var installed = scope
            .ServiceProvider.GetRequiredService<DbContextOptions<UndeclaredDatabase>>()
            .GetExtension<CoreOptionsExtension>()
            .Interceptors!.ToArray();
        Assert.Equal(2, installed.Length);
        Assert.Single(installed, item => item is IDbTransactionInterceptor);
        Assert.Single(installed, item => item is ISaveChangesInterceptor);
    }

    // The context declares its one setting once, so every selected table shares it; selecting a
    // table without declaring it fails before a connection opens.
    [Fact]
    public async Task RlsSelection_WithoutADeclaredSetting_IsRejectedBeforeConnecting()
    {
        var services = new ServiceCollection();
        services.AddPostgresTenantRls<UndeclaredDatabase>();
        services.AddTenantOwnershipSaveGuard<UndeclaredDatabase>();
        using var provider = services.BuildServiceProvider();
        using var connection = new NpgsqlConnection("Host=127.0.0.1;Port=1;Database=unused");
        var options = new DbContextOptionsBuilder<UndeclaredDatabase>().UseNpgsql(connection);
        options.UseRls<UndeclaredDatabase>(provider);
        await using var database = new UndeclaredDatabase(options.Options);
        database.Add(new Note { Partition = "fixed" });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            database.SaveChangesAsync(TestContext.Current.CancellationToken)
        );
        Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
    }

    [Theory]
    [InlineData(nameof(PolicyRow.Text), true)]
    [InlineData(nameof(PolicyRow.MaybeText), true)]
    [InlineData(nameof(PolicyRow.Key), true)]
    [InlineData(nameof(PolicyRow.MaybeKey), true)]
    [InlineData(nameof(PolicyRow.Converted), false)]
    [InlineData(nameof(PolicyRow.Number), false)]
    [InlineData("Missing", false)]
    public void PolicyOnlySelection_OfAProperty_IsAcceptedOnlyForStringOrGuidWithoutConversion(
        string property,
        bool accepted
    )
    {
        var model = new ModelBuilder();
        var entity = model.Entity<PolicyRow>();
        entity.ToTable("policy_rows");
        entity.Property(row => row.Text);
        entity.Property(row => row.MaybeText);
        entity.Property(row => row.Key);
        entity.Property(row => row.MaybeKey);
        entity.Property(row => row.Number);
        entity.Property(row => row.Converted).HasConversion<string>();
        if (accepted)
        {
            Assert.Same(entity, entity.HasRlsPolicy(property));
            Assert.Null(entity.Metadata.FindTenantOwnershipProperty());
            Assert.Empty(entity.Metadata.GetDeclaredQueryFilters());
        }
        else
            Assert.Throws<InvalidOperationException>(() => entity.HasRlsPolicy(property));
    }

    [Fact]
    public void PolicyOnlySelection_OnAnAlreadySelectedEntity_IsRejected()
    {
        using var probe = new Probe();
        var model = new ModelBuilder();
        var notes = model.Entity<Note>();
        notes.ToTable("notes");
        notes.Property(row => row.Partition);
        notes.Property(row => row.Body);
        probe.Own(notes);
        notes.HasRls();
        Assert.Throws<InvalidOperationException>(() => notes.HasRlsPolicy(nameof(Note.Body)));

        var rows = model.Entity<PolicyRow>();
        rows.ToTable("policy_rows");
        rows.Property(row => row.Text);
        rows.Property(row => row.MaybeText);
        rows.HasRlsPolicy(nameof(PolicyRow.Text));
        Assert.Throws<InvalidOperationException>(() =>
            rows.HasRlsPolicy(nameof(PolicyRow.MaybeText))
        );
    }

    [Theory]
    [InlineData("view")]
    [InlineData("shared")]
    public void PolicyOnlySelection_OnAViewOrSharedTable_IsRejected(string shape)
    {
        var model = new ModelBuilder();
        var entity = model.Entity<PolicyRow>();
        entity.Property(row => row.Text);
        if (shape == "view")
            entity.ToView("policy_rows");
        else
        {
            entity.ToTable("policy_rows");
            model.Entity<SharedPolicyRow>().ToTable("policy_rows");
        }

        Assert.False(entity.Metadata.SupportsTenantOwnership());
        Assert.Throws<InvalidOperationException>(() => entity.HasRlsPolicy(nameof(PolicyRow.Text)));
    }

    // 31 two-byte characters and one one-byte character: 63 UTF-8 bytes.
    [Fact]
    public void ModelNames_Of63Utf8Bytes_AreQuotedInThePolicyScript()
    {
        string schema = new('s', 63);
        string table = new string('é', 31) + "a";
        string column = new string('é', 31) + "b";
        string role = new('r', 63);
        using var context = new NamedPolicyContext(schema, table, column, role);

        string script = TenantRls.CreateApplySql(context);

        Assert.Contains($"ON \"{schema}\".\"{table}\" ", script, StringComparison.Ordinal);
        Assert.Contains($"(\"{column}\" ", script, StringComparison.Ordinal);
        Assert.Contains($"TO \"{role}\"", script, StringComparison.Ordinal);
    }

    public static TheoryData<string, string, string> UnusableModelNames =>
        new()
        {
            { new string('s', 64), "notes", "owner" },
            { "app", new string('t', 64), "owner" },
            { "app", "notes", new string('c', 64) },
            // 32 characters, but 64 UTF-8 bytes.
            { "app", new string('é', 32), "owner" },
            { "a\0pp", "notes", "owner" },
            { "app", "no\0tes", "owner" },
            { "app", "notes", "own\0er" },
            { " ", "notes", "owner" },
            { "app", " ", "owner" },
            { "app", "notes", " " },
        };

    [Theory]
    [MemberData(nameof(UnusableModelNames))]
    public async Task ModelName_BlankWithANulOrOver63Utf8Bytes_IsRefusedBeforeUsingTheConnection(
        string schema,
        string table,
        string column
    )
    {
        using var context = new NamedPolicyContext(schema, table, column, "lane");
        string unusable = new[] { schema, table, column }.Single(name =>
            name is not ("app" or "notes" or "owner")
        );

        var refusal = Assert.Throws<ArgumentException>("context", () =>
            TenantRls.CreateApplySql(context)
        );
        // The consumer acts on the entity and the name: a model selects many tables.
        Assert.Contains(nameof(PolicyRow), refusal.Message, StringComparison.Ordinal);
        Assert.Contains($"'{unusable}'", refusal.Message, StringComparison.Ordinal);
        // Closed: a verification that used it first would fail for that reason instead.
        await using var closed = new NpgsqlConnection();
        await Assert.ThrowsAsync<ArgumentException>("context", () =>
            TenantRls.VerifyAsync(context, closed, TestContext.Current.CancellationToken)
        );
    }

    private sealed class PolicyRow
    {
        public Guid Id { get; set; }
        public string Text { get; set; } = "";
        public string? MaybeText { get; set; }
        public Guid Key { get; set; }
        public Guid? MaybeKey { get; set; }
        public Guid Converted { get; set; }
        public int Number { get; set; }
    }

    private sealed class SharedPolicyRow
    {
        public Guid Id { get; set; }
    }

    private sealed class Probe : DbContext
    {
        internal Probe() { }

        internal string Partition { get; } = "selected";
        internal Guid Key { get; } = Guid.NewGuid();
        internal Guid? MaybeKey { get; } = Guid.NewGuid();

        internal void Own(EntityTypeBuilder<Note> entity) =>
            entity.HasTenantOwnership(row => row.Partition, () => Partition, "PartitionScope");

        internal void OwnGuid(EntityTypeBuilder<Ledger> entity) =>
            entity.HasTenantOwnership(row => row.Owner, () => Key, "Scope");

        // The constraint warns, so this models a consumer that suppressed it.
#pragma warning disable CS8714
        internal void OwnNullableGuid(EntityTypeBuilder<Ledger> entity) =>
            entity.HasTenantOwnership(row => row.MaybeOwner, () => MaybeKey, "Scope");
#pragma warning restore CS8714

        internal EntityTypeBuilder<Ledger> OwnText(EntityTypeBuilder<Ledger> entity) =>
            entity.HasTenantOwnership(row => row.Text, () => Partition, "Scope");
    }

    private sealed class Ledger
    {
        public Guid Id { get; set; }
        public Guid Owner { get; set; }
        public Guid? MaybeOwner { get; set; }
        public string Text { get; set; } = "";
    }

    // One policy-only selection with the names under test. Each instance builds its own model.
    private sealed class NamedPolicyContext(string schema, string table, string column, string role)
        : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options
                .UseNpgsql("Host=127.0.0.1;Port=1;Database=unused")
                .EnableServiceProviderCaching(false);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasRlsSetting("app.tenant_id");
            var rows = modelBuilder.Entity<PolicyRow>();
            rows.ToTable(table, schema);
            rows.Property(row => row.Text).HasColumnName(column);
            rows.HasRlsPolicy(nameof(PolicyRow.Text), [role]);
        }
    }

    // Selects a table but declares no setting.
    private sealed class UndeclaredDatabase(DbContextOptions<UndeclaredDatabase> options)
        : DbContext(options)
    {
        private string Partition { get; } = "fixed";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var notes = modelBuilder.Entity<Note>();
            notes.ToTable("notes");
            notes.HasKey(row => row.Id);
            notes.Property(row => row.Partition);
            notes.Ignore(row => row.Detail);
            notes.Ignore(row => row.Review);
            notes.HasTenantOwnership(row => row.Partition, () => Partition, "Scope").HasRls();
        }
    }
}
