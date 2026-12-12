using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres;

// A deliberate copy of the fixed-table check in Gloaming.Messaging.EntityFrameworkCore.Postgres,
// which grants this package no internal access. Keep the copies identical apart from the
// namespace and this note.
//
// The supported shape of a provided table is whatever its Configure* method maps; nothing
// restates it. The method is applied again to an empty model built with the context's provider
// conventions, and the context's design-time model must keep everything it declares: table,
// key, every column facet, nullability and concurrency token, and exactly its foreign keys. A
// context may add annotations, indexes and check constraints. Where the caller names a tenant
// column, tenant ownership may make that column required and a concurrency token. Each caller
// decides query filters.
internal static class FixedTable
{
    private static readonly ConditionalWeakTable<
        IModel,
        ConcurrentDictionary<Type, bool>
    > Verified = new();

    internal static void Require(
        DbContext database,
        Type record,
        string configuration,
        Action<ModelBuilder> configure,
        string? tenant
    )
    {
        var verified = Verified.GetValue(database.Model, _ => new());
        if (verified.ContainsKey(record))
            return;

        string additions = tenant is null
            ? "indexes, check constraints and annotations"
            : $"indexes, check constraints, annotations and tenant ownership of {tenant}";
        string unsupported =
            $"Keep the {record.Name} table, key, columns, foreign keys, indexes and check constraints that {configuration} maps; a context may only add {additions}.";
        var creation = database.GetService<ModelCreationDependencies>();
        var reference = new ModelBuilder(
            creation.ConventionSetBuilder.CreateConventionSet(),
            creation.ModelDependencies
        );
        try
        {
            configure(reference);
        }
        catch (ArgumentException error)
        {
            // The mapping refuses names it would never map, such as one table for two records.
            throw new InvalidOperationException(unsupported, error);
        }

        var expected = creation
            .ModelRuntimeInitializer.Initialize(
                reference.FinalizeModel(),
                designTime: true,
                validationLogger: null
            )
            .FindEntityType(record)!;
        var design = database.GetService<IDesignTimeModel>().Model;
        if (!Matches(design.FindEntityType(record)!, expected, design, tenant))
            throw new InvalidOperationException(unsupported);

        verified.TryAdd(record, true);
    }

    private static bool Matches(
        IEntityType actual,
        IEntityType expected,
        IModel design,
        string? tenant
    )
    {
        if (
            actual.BaseType is not null
            || actual.GetDerivedTypes().Any()
            || actual.IsOwned()
            || actual.GetViewName() is not null
            || actual.GetTableName() != expected.GetTableName()
            || actual.GetSchema() != expected.GetSchema()
            || actual.GetTableName() is not { } table
            || design
                .GetEntityTypes()
                .Any(other =>
                    other != actual
                    && other.GetTableName() == table
                    && other.GetSchema() == actual.GetSchema()
                )
            || !Names(actual.FindPrimaryKey()?.Properties)
                .SequenceEqual(Names(expected.FindPrimaryKey()?.Properties))
            || actual.GetProperties().Count() != expected.GetProperties().Count()
        )
            return false;

        var store = StoreObjectIdentifier.Table(table, actual.GetSchema());
        return expected
                .GetProperties()
                .All(property =>
                    actual.FindProperty(property.Name) is { } candidate
                    // A split mapping moves a column off this table, so its name differs here.
                    && Column(candidate, store).SequenceEqual(Column(property, store))
                    && (
                        candidate.IsNullable == property.IsNullable
                            && candidate.IsConcurrencyToken == property.IsConcurrencyToken
                        // Tenant ownership makes its column required and a concurrency token.
                        || property.Name == tenant
                            && !candidate.IsNullable
                            && candidate.IsConcurrencyToken
                    )
                )
            && actual
                .GetForeignKeys()
                .Select(ForeignKey)
                .Order(StringComparer.Ordinal)
                .SequenceEqual(
                    expected.GetForeignKeys().Select(ForeignKey).Order(StringComparer.Ordinal)
                )
            && expected
                .GetIndexes()
                .All(index =>
                    actual
                        .GetIndexes()
                        .Any(candidate =>
                            candidate.IsUnique == index.IsUnique
                            && candidate.GetFilter() == index.GetFilter()
                            && Names(candidate.Properties).SequenceEqual(Names(index.Properties))
                        )
                )
            && expected
                .GetCheckConstraints()
                .All(constraint =>
                    actual.FindCheckConstraint(constraint.ModelName)?.Sql == constraint.Sql
                );
    }

    private static object?[] Column(IProperty property, StoreObjectIdentifier store) =>
        [
            property.ClrType,
            property.IsShadowProperty(),
            property.GetColumnName(store),
            property.GetColumnType(),
            property.GetMaxLength(),
            property.GetPrecision(),
            property.GetScale(),
            property.IsUnicode(),
            property.IsFixedLength(),
            property.GetCollation(),
            property.GetDefaultValue(),
            property.GetDefaultValueSql(),
            property.GetComputedColumnSql(),
            property.ValueGenerated,
            property.GetBeforeSaveBehavior(),
            property.GetAfterSaveBehavior(),
            property.GetValueConverter()?.GetType(),
            property.GetProviderClrType(),
        ];

    private static string ForeignKey(IForeignKey key) =>
        string.Join(
            '|',
            key.PrincipalEntityType.ClrType.FullName,
            string.Join(',', Names(key.Properties)),
            string.Join(',', Names(key.PrincipalKey.Properties)),
            key.DeleteBehavior,
            key.IsUnique,
            key.IsRequired
        );

    private static IEnumerable<string> Names(IEnumerable<IProperty>? properties) =>
        properties?.Select(property => property.Name) ?? [];
}
