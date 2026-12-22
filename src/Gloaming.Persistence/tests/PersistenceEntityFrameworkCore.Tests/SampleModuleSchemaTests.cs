using Gloaming.Samples.PersistenceDemo.Inventory;
using Gloaming.Samples.PersistenceDemo.Sales;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Gloaming.Persistence.EntityFrameworkCore.Tests;

// The PersistenceDemo sample's modules each keep their mapping and migrations in their own schema.
public sealed class SampleModuleSchemaTests
{
    [Theory]
    [InlineData("inventory")]
    [InlineData("sales")]
    public void ModuleMappingsAndMigrations_OfEachSampleModule_StayInTheirOwnSchema(string module)
    {
        using DbContext context =
            module == "inventory"
                ? new InventoryDesignTimeFactory().CreateDbContext([])
                : new SalesDesignTimeFactory().CreateDbContext([]);
        Type[] ownedTypes =
            module == "inventory"
                ? [typeof(StockReference)]
                : [typeof(CustomerAddressReference), typeof(CustomerReference)];
        Type[] expectedTypes =
            module == "inventory"
                ? [typeof(ReferenceCategory), typeof(StockReference)]
                : [typeof(CustomerAddressReference), typeof(CustomerReference)];
        Assert.Equal(
            expectedTypes,
            context
                .Model.GetEntityTypes()
                .Select(entity => entity.ClrType)
                .OrderBy(type => type.Name)
        );
        Assert.All(context.Model.GetEntityTypes(), entity =>
            Assert.Equal(module, entity.GetSchema())
        );
        foreach (Type ownedType in ownedTypes)
        {
            var owned = context.Model.FindEntityType(ownedType)!;
            Assert.True(owned.FindProperty("OrganizationKey")!.IsConcurrencyToken);
            Assert.Contains(owned.GetDeclaredQueryFilters(), filter =>
                filter.Key == "OrganizationScope"
            );
        }
        if (module == "inventory")
            Assert.Empty(
                context.Model.FindEntityType(typeof(ReferenceCategory))!.GetDeclaredQueryFilters()
            );
        else
        {
            var version = context
                .Model.FindEntityType(typeof(CustomerReference))!
                .FindProperty(nameof(CustomerReference.Version))!;
            Assert.True(version.IsConcurrencyToken);
            Assert.Equal(ValueGenerated.Never, version.ValueGenerated);
            Assert.Equal(1L, version.GetDefaultValue());
            var address = context.Model.FindEntityType(typeof(CustomerAddressReference))!;
            var relation = Assert.Single(address.GetForeignKeys());
            Assert.Equal(typeof(CustomerReference), relation.PrincipalEntityType.ClrType);
            Assert.Equal(
                ["OrganizationKey", "CustomerId"],
                relation.Properties.Select(property => property.Name)
            );
            Assert.Equal(
                ["OrganizationKey", "Id"],
                relation.PrincipalKey.Properties.Select(property => property.Name)
            );
            Assert.True(relation.IsRequired);
            Assert.Equal(DeleteBehavior.Restrict, relation.DeleteBehavior);
        }

        var assembly = context.GetService<IMigrationsAssembly>();
        Assert.NotEmpty(assembly.Migrations);
        foreach (var migrationType in assembly.Migrations.Values)
        {
            Migration migration = assembly.CreateMigration(
                migrationType,
                context.Database.ProviderName!
            );
            Assert.NotEmpty(migration.UpOperations);
            Assert.NotEmpty(migration.DownOperations);
            foreach (
                MigrationOperation operation in migration.UpOperations.Concat(
                    migration.DownOperations
                )
            )
                AssertWithinSchema(operation, module);
        }

        Assert.False(context.Database.HasPendingModelChanges());

        // Gloaming's bookkeeping annotations name the context member without an assembly
        // version, so a version bump or a rebuild doesn't rewrite the module's snapshot.
        object?[] members =
        [
            .. context
                .Model.GetEntityTypes()
                .Concat<IReadOnlyEntityType>(assembly.ModelSnapshot!.Model.GetEntityTypes())
                .Select(entity => entity.FindAnnotation("Gloaming:TenantContextMember")?.Value)
                .Where(value => value is not null),
        ];
        Assert.Equal(2 * ownedTypes.Length, members.Length);
        Assert.All(members, member =>
            Assert.Equal($"{context.GetType().FullName}|RequiredOrganizationKey", member)
        );
    }

    // Every table operation and foreign key stays in the module's schema. Other operations, such
    // as raw SQL or sequences, need a review of their schema before this test accepts them.
    private static void AssertWithinSchema(MigrationOperation operation, string module)
    {
        string operationName = operation.GetType().Name;
        switch (operation)
        {
            case EnsureSchemaOperation schema:
                Assert.Equal(module, schema.Name);
                break;
            // A rename names its source schema in Schema and its destination in NewSchema.
            case RenameTableOperation rename:
                Assert.True(
                    rename.Schema == module && rename.NewSchema == module,
                    $"{operationName} moves {rename.Schema}.{rename.Name} to {rename.NewSchema ?? "the default schema"}."
                );
                break;
            case ITableMigrationOperation table:
                Assert.True(table.Schema == module, $"{operationName} targets {table.Schema}.");
                break;
            default:
                Assert.Fail($"Review schema ownership before allowing {operationName}.");
                break;
        }

        IEnumerable<AddForeignKeyOperation> foreignKeys = operation switch
        {
            CreateTableOperation table => table.ForeignKeys,
            AddForeignKeyOperation foreign => [foreign],
            _ => [],
        };
        Assert.All(foreignKeys, foreign =>
            Assert.True(
                foreign.PrincipalSchema == module,
                $"{foreign.Name} references {foreign.PrincipalSchema}."
            )
        );
    }
}
