using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Messaging.EntityFrameworkCore;

/// <summary>
/// Holds a provided table to the mapping its <c>Configure*</c> method declares, whatever the EF
/// provider. The PostgreSQL, recurrence and workflow packages run it when they construct their
/// operations (the provider-neutral <see cref="EfOutbox{TDbContext}"/> checks only that the
/// outbox model is configured); a package that provides its own Messaging table calls it the
/// same way.
/// </summary>
/// <remarks>
/// The check applies the <c>Configure*</c> method to an empty model built with the context's
/// provider conventions, without the context's <c>ConfigureConventions</c>, and compares the
/// context's design-time model with it. The context must keep the table, schema and key; each
/// column's name, facets, nullability and concurrency token, and its value converter's type and
/// provider CLR type (the converter's delegates are not compared, so a <c>Configure*</c> method
/// that needs a particular conversion declares a converter type of its own); exactly the
/// declared foreign keys; and each declared index and check constraint. It may add indexes, check
/// constraints and annotations, and tenant ownership of the named tenant property. The record
/// must not map to a view, be owned or inherited, or share its table with another entity type.
/// Query filters are not compared: each caller decides whether its record accepts them. No
/// connection is opened.
/// </remarks>
public static class ProvidedTable
{
    private static readonly ConditionalWeakTable<
        IModel,
        ConcurrentDictionary<(Type, string, string?), bool>
    > Verified = new();

    /// <summary>
    /// Throws when the context's model changes the table that <paramref name="configure"/> maps
    /// for <typeparamref name="TRecord"/> beyond the additions this check accepts.
    /// </summary>
    /// <typeparam name="TRecord">The provided record whose table is checked.</typeparam>
    /// <param name="database">The context whose design-time model is checked.</param>
    /// <param name="configurationName">
    /// The name of the <c>Configure*</c> method, which the failure message names.
    /// </param>
    /// <param name="configure">
    /// Applies the <c>Configure*</c> method to the given empty model, with the schema and table
    /// names the context's model maps.
    /// </param>
    /// <param name="tenantProperty">
    /// The property that tenant ownership may make required and a concurrency token, or
    /// <see langword="null"/> when the record accepts no tenant ownership.
    /// </param>
    /// <remarks>
    /// A passing check is remembered for the context's model, the record, the configuration name
    /// and the tenant property, so <paramref name="configure"/> must map the same table on every
    /// call with these values.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="configurationName"/> is blank, or <paramref name="configure"/> does not map
    /// <typeparamref name="TRecord"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The context does not map <typeparamref name="TRecord"/>, or its mapping differs from the
    /// declared one beyond the accepted additions.
    /// </exception>
    public static void RequireMapping<TRecord>(
        DbContext database,
        string configurationName,
        Action<ModelBuilder> configure,
        string? tenantProperty = null
    )
        where TRecord : class
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(configurationName);
        ArgumentNullException.ThrowIfNull(configure);

        var record = typeof(TRecord);
        var key = (record, configurationName, tenantProperty);
        var verified = Verified.GetValue(database.Model, _ => new());
        if (verified.ContainsKey(key))
            return;

        string additions = tenantProperty is null
            ? "indexes, check constraints and annotations"
            : $"indexes, check constraints, annotations and tenant ownership of {tenantProperty}";
        string unsupported =
            $"Keep the {record.Name} table, key, columns, foreign keys, indexes and check constraints that {configurationName} maps; a context may only add {additions}.";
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
            .FindEntityType(record)
            ?? throw new ArgumentException(
                $"The configuration does not map {record.Name}.",
                nameof(configure)
            );
        var design = database.GetService<IDesignTimeModel>().Model;
        if (
            design.FindEntityType(record) is not { } actual
            || !Matches(actual, expected, design, tenantProperty)
        )
            throw new InvalidOperationException(unsupported);

        verified.TryAdd(key, true);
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

    private static IEnumerable<string> Names(IEnumerable<IPropertyBase>? properties) =>
        properties?.Select(property => property.Name) ?? [];
}
