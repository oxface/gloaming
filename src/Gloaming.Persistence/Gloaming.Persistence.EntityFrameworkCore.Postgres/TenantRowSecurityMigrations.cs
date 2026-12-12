using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

/// <summary>Opt-in migration scaffolding of tenant row security policies from the model.</summary>
public static class TenantRowSecurityMigrations
{
    /// <summary>Scaffolds the policy of every table selected with <c>WithRls</c> or
    /// <c>WithRlsPolicy</c> into EF migrations. Each selected table carries a
    /// <c>Gloaming:TenantRowSecurity</c> annotation with its policy column, setting, column type
    /// and any exempt roles. EF's model differ records the annotation in the snapshot and in
    /// <c>CreateTable</c> and <c>AlterTable</c> operations; the migrations SQL generator turns
    /// those operations into the <c>gloaming_tenant</c> policy, and the
    /// <c>gloaming_tenant_exempt</c> policy for exempt roles, when the migration is applied or
    /// scripted. Tables that are not selected get no policy SQL.
    /// <para>Install it in both the design-time options and the options that apply migrations.
    /// Without it, the annotation in a migration is ignored and the table changes apply without
    /// policies; run <see cref="TenantRowSecurityInventory"/> after applying migrations to detect
    /// that. It replaces EF's <see cref="IRelationalAnnotationProvider"/> and
    /// <see cref="IMigrationsSqlGenerator"/> with Npgsql-derived implementations; don't replace
    /// those services again.</para></summary>
    /// <param name="options">Options configured with <c>UseNpgsql</c>.</param>
    public static DbContextOptionsBuilder UseTenantRowSecurityMigrations(
        this DbContextOptionsBuilder options
    )
    {
        ArgumentNullException.ThrowIfNull(options);

        ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(
            options.Options.FindExtension<Extension>() ?? new Extension()
        );
        return options
            .ReplaceService<IRelationalAnnotationProvider, TenantRowSecurityAnnotationProvider>()
            .ReplaceService<IMigrationsSqlGenerator, TenantRowSecurityMigrationsSqlGenerator>();
    }

    /// <inheritdoc cref="UseTenantRowSecurityMigrations(DbContextOptionsBuilder)"/>
    public static DbContextOptionsBuilder<TContext> UseTenantRowSecurityMigrations<TContext>(
        this DbContextOptionsBuilder<TContext> options
    )
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)
            UseTenantRowSecurityMigrations((DbContextOptionsBuilder)options);

    // Adds the convention below to the model of every context built with these options.
    private sealed class Extension : IDbContextOptionsExtension
    {
        private DbContextOptionsExtensionInfo? _info;

        public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

        public void ApplyServices(IServiceCollection services) =>
            new EntityFrameworkServicesBuilder(services).TryAdd<IConventionSetPlugin, Plugin>();

        public void Validate(IDbContextOptions options) { }

        private sealed class ExtensionInfo(IDbContextOptionsExtension extension)
            : DbContextOptionsExtensionInfo(extension)
        {
            public override bool IsDatabaseProvider => false;

            public override string LogFragment => "using tenant row security migrations ";

            public override int GetServiceProviderHashCode() => 0;

            public override bool ShouldUseSameServiceProvider(
                DbContextOptionsExtensionInfo other
            ) => other is ExtensionInfo;

            public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) =>
                debugInfo["Gloaming:TenantRowSecurityMigrations"] = "1";
        }
    }

    private sealed class Plugin : IConventionSetPlugin
    {
        public ConventionSet ModifyConventions(ConventionSet conventionSet)
        {
            conventionSet.Add(new PolicyConvention());
            return conventionSet;
        }
    }

    // Stores the annotation on each selected entity type once column names and store types are
    // final, so the snapshot generator writes it like any other table annotation.
    private sealed class PolicyConvention : IModelFinalizingConvention
    {
        public void ProcessModelFinalizing(
            IConventionModelBuilder modelBuilder,
            IConventionContext<IConventionModelBuilder> context
        )
        {
            foreach (
                var (entity, target) in TenantRowSecurityExtensions.SelectedTables(
                    modelBuilder.Metadata,
                    checkTypeMappings: false
                )
            )
                ((IConventionEntityType)entity).Builder.HasAnnotation(
                    TenantRowSecurityPolicy.Annotation,
                    TenantRowSecurityPolicy.From(target).Serialize()
                );
        }
    }
}
