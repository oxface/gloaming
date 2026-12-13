using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

public sealed class DeclarationTests
{
    [Fact]
    public void RlsRequiresOwnershipAndRejectsDuplicateSelectionWithoutChangingTheEfFilter()
    {
        using var probe = new Probe();
        var model = new ModelBuilder();
        var entity = model.Entity<Note>();
        entity.ToTable("notes");
        entity.Property(row => row.Partition);
        Assert.Throws<InvalidOperationException>(() => entity.WithRls(ProofDatabase.Setting));
        probe.Own(entity);
        entity.WithRls(ProofDatabase.Setting);
        Assert.Equal(nameof(Note.Partition), entity.Metadata.FindTenantOwnershipProperty()!.Name);
        Assert.Single(entity.Metadata.GetDeclaredQueryFilters());
        Assert.Throws<InvalidOperationException>(() => entity.WithRls(ProofDatabase.Setting));
    }

    [Theory]
    [InlineData("guid")]
    [InlineData("nullable")]
    [InlineData("generated")]
    [InlineData("guid-to-string")]
    [InlineData("string-to-guid")]
    public void GuidOwnershipIsSelectableOnlyWhenRequiredUngeneratedAndUnconverted(string shape)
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
            Assert.Same(entity, entity.WithRls(ProofDatabase.Setting));
        else
            Assert.Throws<InvalidOperationException>(() => entity.WithRls(ProofDatabase.Setting));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GuidOwnershipOnANonUuidColumnFailsBeforeOpeningAConnection(bool converted)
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
        operation.Database.Add(new LedgerEntry { Owner = LedgerDatabase.Alpha });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.Database.SaveChangesAsync(TestContext.Current.CancellationToken)
        );
        Assert.Contains(
            converted ? "RLS requires HasTenantOwnership" : "or uuid Guid ownership",
            failure.Message,
            StringComparison.Ordinal
        );
        Assert.Equal(
            System.Data.ConnectionState.Closed,
            operation.Database.Database.GetDbConnection().State
        );
    }

    // Applied after OnModelCreating, so WithRls has already accepted the Guid declaration.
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
    public void MigrationHelperEmitsTheTextOrUuidPolicyForTheDeclaredColumnType()
    {
        string Sql(TenantColumnType? type)
        {
            var migration = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
            if (type is { } columnType)
                migration.EnableTenantRowSecurity(
                    "ledger",
                    "owner",
                    "consumer.tenant_id",
                    "app",
                    columnType
                );
            else
                migration.EnableTenantRowSecurity("ledger", "owner", "consumer.tenant_id", "app");

            return Assert.IsType<SqlOperation>(Assert.Single(migration.Operations)).Sql;
        }

        const string Text =
            "\"owner\" COLLATE \"C\" = NULLIF(current_setting('consumer.tenant_id', true), '')";
        Assert.Equal(Sql(null), Sql(TenantColumnType.Text));
        Assert.Contains($"USING ({Text}) WITH CHECK ({Text})", Sql(null), StringComparison.Ordinal);
        const string Uuid =
            "\"owner\" = NULLIF(current_setting('consumer.tenant_id', true), '')::uuid";
        string uuid = Sql(TenantColumnType.Uuid);
        Assert.Contains($"USING ({Uuid}) WITH CHECK ({Uuid})", uuid, StringComparison.Ordinal);
        Assert.DoesNotContain("COLLATE", uuid, StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => Sql(default(TenantColumnType)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Sql((TenantColumnType)3));
    }

    [Fact]
    public async Task BlankPaddedOwnershipFailsBeforeOpeningAConnection()
    {
        await using var operation = new Operation(
            "Host=127.0.0.1;Port=1;Database=unused",
            ProofDatabase.Alpha,
            configure: options =>
                options.ReplaceService<IModelCustomizer, FixedWidthModelCustomizer>()
        );
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.Database.SaveChangesAsync(TestContext.Current.CancellationToken)
        );
        Assert.Contains("text or character varying", failure.Message, StringComparison.Ordinal);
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
    public void DeclarationsAndMigrationRejectUnsupportedSettingNames(string setting)
    {
        using var probe = new Probe();
        var model = new ModelBuilder();
        var entity = model.Entity<Note>();
        entity.ToTable("notes");
        entity.Property(row => row.Partition);
        probe.Own(entity);
        Assert.Equal(
            "settingName",
            Assert.Throws<ArgumentException>(() => entity.WithRls(setting)).ParamName
        );
        Assert.Equal(
            "settingName",
            Assert
                .Throws<ArgumentException>(() =>
                    entity.WithRlsPolicy(nameof(Note.Partition), setting)
                )
                .ParamName
        );
        Assert.Equal(
            "settingName",
            Assert
                .Throws<ArgumentException>(() =>
                    new MigrationBuilder(
                        "Npgsql.EntityFrameworkCore.PostgreSQL"
                    ).EnableTenantRowSecurity("notes", "partition", setting)
                )
                .ParamName
        );
    }

    [Fact]
    public async Task ConflictingTableSettingsFailBeforeOpeningOrResolvingTenancy()
    {
        var services = new ServiceCollection();
        services.AddPostgresTenantRowSecurity<ConflictingDatabase>();
        using var provider = services.BuildServiceProvider();
        using var connection = new NpgsqlConnection("Host=127.0.0.1;Port=1;Database=unused");
        var options = new DbContextOptionsBuilder<ConflictingDatabase>().UseNpgsql(connection);
        options.UseRls<ConflictingDatabase>(provider);
        await using var database = new ConflictingDatabase(options.Options);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            database.Set<Note>().CountAsync(TestContext.Current.CancellationToken)
        );
        Assert.Contains("one authoritative RLS setting", failure.Message, StringComparison.Ordinal);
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
    public void PolicyOnlySelectionTakesAStringOrGuidPropertyWithoutOwnership(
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
            Assert.Same(entity, entity.WithRlsPolicy(property, ProofDatabase.Setting));
            Assert.Null(entity.Metadata.FindTenantOwnershipProperty());
            Assert.Empty(entity.Metadata.GetDeclaredQueryFilters());
        }
        else
            Assert.Throws<InvalidOperationException>(() =>
                entity.WithRlsPolicy(property, ProofDatabase.Setting)
            );
    }

    [Fact]
    public void PolicyOnlySelectionSharesTheContextSettingAndIsDeclaredOncePerEntity()
    {
        using var probe = new Probe();
        var model = new ModelBuilder();
        var notes = model.Entity<Note>();
        notes.ToTable("notes");
        notes.Property(row => row.Partition);
        notes.Property(row => row.Body);
        probe.Own(notes);
        notes.WithRls(ProofDatabase.Setting);
        Assert.Throws<InvalidOperationException>(() =>
            notes.WithRlsPolicy(nameof(Note.Body), ProofDatabase.Setting)
        );

        var rows = model.Entity<PolicyRow>();
        rows.ToTable("policy_rows");
        rows.Property(row => row.Text);
        rows.Property(row => row.MaybeText);
        Assert.Throws<ArgumentException>(() => rows.WithRlsPolicy(nameof(PolicyRow.Text), "Bad"));
        Assert.Throws<InvalidOperationException>(() =>
            rows.WithRlsPolicy(nameof(PolicyRow.Text), "consumer.other")
        );
        rows.WithRlsPolicy(nameof(PolicyRow.Text), ProofDatabase.Setting);
        Assert.Throws<InvalidOperationException>(() =>
            rows.WithRlsPolicy(nameof(PolicyRow.MaybeText), ProofDatabase.Setting)
        );
    }

    [Theory]
    [InlineData("view")]
    [InlineData("shared")]
    public void PolicyOnlySelectionRequiresAnOrdinaryUnsharedTable(string shape)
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
        var failure = Assert.Throws<InvalidOperationException>(() =>
            entity.WithRlsPolicy(nameof(PolicyRow.Text), ProofDatabase.Setting)
        );
        Assert.Contains(
            "on an ordinary, unshared table",
            failure.Message,
            StringComparison.Ordinal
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

    private sealed class ConflictingDatabase(DbContextOptions<ConflictingDatabase> options)
        : DbContext(options)
    {
        private string Partition { get; } = "fixed";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var first = modelBuilder.Entity<Note>();
            first.ToTable("first");
            first.HasKey(row => row.Id);
            first.Property(row => row.Partition);
            first
                .HasTenantOwnership(row => row.Partition, () => Partition, "Scope")
                .WithRls("first.tenant");
            var second = modelBuilder.Entity<OtherNote>();
            second.ToTable("second");
            second.HasKey(row => row.Id);
            second.Property(row => row.Partition);
            second
                .HasTenantOwnership(row => row.Partition, () => Partition, "Scope")
                .WithRls("second.tenant");
        }
    }

    private sealed class OtherNote
    {
        public Guid Id { get; set; }
        public string Partition { get; set; } = "";
    }
}
