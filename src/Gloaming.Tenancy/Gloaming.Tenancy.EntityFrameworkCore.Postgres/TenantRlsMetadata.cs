using System.Runtime.CompilerServices;
using Gloaming.AdoNet.Postgres.StorageAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

// The annotations that declare tenant row security in a model, the rules for their values, and
// the cached reading of a completed model.
internal static class TenantRlsMetadata
{
    internal const string CapabilityKey = "postgres-tenant-rls";
    internal const string SettingAnnotation = "Gloaming:PostgresTenantRlsSetting";
    internal const string SelectedAnnotation = "Gloaming:PostgresTenantRls";
    internal const string PolicyPropertyAnnotation = "Gloaming:PostgresTenantRlsPolicyProperty";
    internal const string ExemptRolesAnnotation = "Gloaming:PostgresTenantRlsExemptRoles";
    private static readonly ConditionalWeakTable<IModel, RlsSelection> Selections = new();

    internal static string? Setting(IModel model) => Selected(model).Setting;

    internal static IReadOnlyList<PolicyTarget> Targets(IModel model) => Selected(model).Targets;

    // Without the tenant-owned entities, whose owner the ownership guard compares.
    internal static IReadOnlyDictionary<IEntityType, IProperty> SavedKeys(IModel model) =>
        Selected(model).SavedKeys;

    // Unquoted lowercase identifiers only. PostgreSQL treats even a quoted "public" in a role
    // list as PUBLIC, which would exempt every session, and reserves "none" and pg_ roles.
    internal static void ValidateRole(string? role, string parameterName)
    {
        if (
            string.IsNullOrEmpty(role)
            || !PostgresIdentifier.IsValid(role)
            || !(char.IsAsciiLetterLower(role[0]) || role[0] == '_')
            || role.Any(character =>
                !(
                    char.IsAsciiLetterLower(character)
                    || char.IsAsciiDigit(character)
                    || character == '_'
                )
            )
            || role is "public" or "none"
            || role.StartsWith("pg_", StringComparison.Ordinal)
        )
            throw new ArgumentException(
                "Use an unquoted lowercase PostgreSQL role name other than public, none or a pg_ role.",
                parameterName
            );
    }

    internal static string[] ValidateExemptRoles(
        IReadOnlyCollection<string> roles,
        string parameterName
    )
    {
        var distinct = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string role in roles)
        {
            ValidateRole(role, parameterName);

            if (!distinct.Add(role))
                throw new ArgumentException(
                    $"Exempt role '{role}' is listed more than once.",
                    parameterName
                );
        }

        return [.. distinct];
    }

    private static RlsSelection Selected(IModel model)
    {
        return Selections.GetValue(model, Validate);

        static RlsSelection Validate(IModel model)
        {
            // The values were read from annotations, so no argument of the caller is at fault.
            try
            {
                var savedKeys = new Dictionary<IEntityType, IProperty>();
                var targets = SelectedTables(model, savedKeys);
                return new(targets.FirstOrDefault()?.Setting, targets, savedKeys);
            }
            catch (ArgumentException invalid)
            {
                throw new InvalidOperationException(
                    $"Row security cannot use a value that the model declares. {invalid.Message}",
                    invalid
                );
            }
        }
    }

    // Validation of every selected table of a completed model, shared by runtime setup,
    // ApplyAsync and the verifier.
    private static List<PolicyTarget> SelectedTables(
        IModel model,
        Dictionary<IEntityType, IProperty> savedKeys
    )
    {
        var targets = new List<PolicyTarget>();
        foreach (var entity in model.GetEntityTypes())
        {
            if (entity.FindAnnotation(SelectedAnnotation) is null)
                continue;

            if (model.FindAnnotation(SettingAnnotation)?.Value is not string setting)
                throw new InvalidOperationException(
                    "Declare the context's RLS setting with modelBuilder.HasRlsSetting."
                );

            ValidateSetting(setting, SettingAnnotation);

            var property = entity.FindAnnotation(PolicyPropertyAnnotation)?.Value
                is string policyProperty
                ? ValidatePolicyProperty(entity, policyProperty)
                : ValidateOwnership(entity);
            var columnType = ColumnType(property);
            string table = entity.GetTableName()!;
            string? schema = entity.GetSchema();
            string column = property.GetColumnName(StoreObjectIdentifier.Table(table, schema))
                ?? throw new InvalidOperationException(
                    $"RLS policy property '{property.Name}' has no mapped column on table '{table}'."
                );
            string[] exemptRoles = ValidateExemptRoles(
                entity.FindAnnotation(ExemptRolesAnnotation)?.Value as string[] ?? [],
                ExemptRolesAnnotation
            );
            targets.Add(
                new(schema, table, column, setting, columnType, exemptRoles, entity.DisplayName())
            );
            if (property != entity.FindTenantOwnershipProperty())
                savedKeys.Add(entity, (IProperty)property);
        }

        return targets;
    }

    internal static IReadOnlyProperty ValidateOwnership(IReadOnlyEntityType entity)
    {
        var property = entity.FindTenantOwnershipProperty();
        if (
            property is null
            || (property.ClrType != typeof(string) && property.ClrType != typeof(Guid))
            || property.IsNullable
            || !property.IsConcurrencyToken
            || property.ValueGenerated != ValueGenerated.Never
            || property.GetValueConverter() is not null
            || property.GetProviderClrType() is not null
            || !entity.SupportsTenantOwnership()
        )
            throw new InvalidOperationException(
                "RLS requires HasTenantOwnership on an ordinary, unshared text-key or uuid-key table without converters."
            );

        return property;
    }

    internal static IReadOnlyProperty ValidatePolicyProperty(
        IReadOnlyEntityType entity,
        string propertyName
    )
    {
        var property = entity.FindProperty(propertyName);
        var type = property is null
            ? null
            : Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        if (
            property is null
            || (type != typeof(string) && type != typeof(Guid))
            || property.GetValueConverter() is not null
            || property.GetProviderClrType() is not null
            || !entity.SupportsTenantOwnership()
        )
            throw new InvalidOperationException(
                "An RLS policy requires a mapped string or Guid property without converters on an ordinary, unshared table."
            );

        return property;
    }

    // Completed-model check of the policy column for either declaration.
    private static TenantColumnType ColumnType(IReadOnlyProperty property)
    {
        var type =
            (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(Guid)
                ? TenantColumnType.Uuid
                : TenantColumnType.Text;
        string store = property.GetRelationalTypeMapping().StoreTypeNameBase;
        if (
            property.GetTypeMapping().Converter is not null
            || !(
                type == TenantColumnType.Uuid
                    ? store is "uuid"
                    : store is "text" or "character varying" or "varchar"
            )
        )
            throw new InvalidOperationException(
                "RLS supports only unconverted PostgreSQL text or character varying string ownership, or uuid Guid ownership."
            );

        return type;
    }

    internal static void ValidateSetting(string setting, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(setting, parameterName);

        var parts = setting.Split('.');
        if (
            parts.Length < 2
            || parts.Any(part =>
                part.Length == 0
                || !(char.IsAsciiLetterLower(part[0]) || part[0] == '_')
                || part.Any(character =>
                    !(
                        char.IsAsciiLetterLower(character)
                        || char.IsAsciiDigit(character)
                        || character == '_'
                    )
                )
            )
        )
            throw new ArgumentException(
                "Use a qualified lowercase PostgreSQL custom setting name.",
                parameterName
            );
    }
}
