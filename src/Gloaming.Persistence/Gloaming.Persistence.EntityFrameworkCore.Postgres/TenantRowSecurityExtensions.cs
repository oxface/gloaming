using System.Runtime.CompilerServices;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

/// <summary>Declares optional tenant row security and explicit native policy migration operations for consumer-owned tables.</summary>
public static class TenantRowSecurityExtensions
{
    internal const string Capability = "postgres-tenant-rls";
    internal const string SettingAnnotation = "Gloaming:PostgresTenantRlsSetting";
    internal const string PolicyPropertyAnnotation = "Gloaming:PostgresTenantRlsPolicyProperty";
    internal const string Policy = "gloaming_tenant";
    private static readonly ConditionalWeakTable<IModel, Selection> Selections = new();

    private sealed record Selection(string? Setting, IReadOnlyList<PolicyTarget> Targets);

    // One selected table of a completed model, as the deployed-policy verifier expects it.
    internal sealed record PolicyTarget(
        string? Schema,
        string Table,
        string Column,
        string Setting,
        TenantColumnType ColumnType
    );

    /// <summary>Selects automatic transaction-local context for an explicitly tenant-owned table:
    /// a <c>string</c> on <c>text</c>/<c>varchar</c> or a <c>Guid</c> on <c>uuid</c>.
    /// Policies must also be deployed through reviewed migrations.</summary>
    public static EntityTypeBuilder<TEntity> WithRls<TEntity>(
        this EntityTypeBuilder<TEntity> entity,
        string settingName
    )
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);
        ValidateSetting(settingName);
        ValidateOwnership(entity.Metadata);
        Select(entity, settingName);
        return entity;
    }

    /// <summary>Selects a table that only its deployed policy scopes, by a <c>string</c> property on
    /// <c>text</c>/<c>varchar</c> or a <c>Guid</c> property on <c>uuid</c>; either may be nullable,
    /// and NULL rows are invisible. Use it on entities another package configures, such as audit
    /// history, without <c>HasTenantOwnership</c>. Like <see cref="WithRls{TEntity}"/>, it uses the
    /// context's one setting and selects runtime setup. Policies must also be deployed.</summary>
    public static EntityTypeBuilder WithRlsPolicy(
        this EntityTypeBuilder entity,
        string propertyName,
        string settingName
    )
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        ValidateSetting(settingName);
        ValidatePolicyProperty(entity.Metadata, propertyName);
        Select(entity, settingName);
        entity.HasAnnotation(PolicyPropertyAnnotation, propertyName);
        return entity;
    }

    /// <summary>Emits explicit versioned read/write policies; does not grant runtime privileges.
    /// Pass the mapped column's type: the helper cannot infer it from the model.</summary>
    public static MigrationBuilder EnableTenantRowSecurity(
        this MigrationBuilder migration,
        string table,
        string tenantColumn,
        string settingName,
        string? schema = null,
        TenantColumnType columnType = TenantColumnType.Text
    )
    {
        ArgumentNullException.ThrowIfNull(migration);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantColumn);
        ValidateSetting(settingName);

        migration.Sql(
            EnableSql(Table(table, schema), Predicate(tenantColumn, settingName, columnType))
        );
        return migration;
    }

    /// <summary>Reverses this policy and its table flags. Review other policies before disabling RLS.</summary>
    public static MigrationBuilder DisableTenantRowSecurity(
        this MigrationBuilder migration,
        string table,
        string? schema = null
    )
    {
        ArgumentNullException.ThrowIfNull(migration);

        migration.Sql(DisableSql(Table(table, schema), ifExists: false));
        return migration;
    }

    internal static string? Setting(IModel model) => Selected(model).Setting;

    internal static IReadOnlyList<PolicyTarget> Targets(IModel model) => Selected(model).Targets;

    // The explicit helpers and the scaffolding emit the same statements.
    internal static string EnableSql(string target, string predicate) => $"""
        ALTER TABLE {target} ENABLE ROW LEVEL SECURITY;
        ALTER TABLE {target} FORCE ROW LEVEL SECURITY;
        {CreatePolicy(target, predicate)}
        """;

    internal static string DropPolicySql(string target, bool ifExists) =>
        $"DROP POLICY {(ifExists ? "IF EXISTS " : "")}{Policy} ON {target};";

    internal static string DisableSql(string target, bool ifExists) => $"""
        {DropPolicySql(target, ifExists)}
        ALTER TABLE {target} NO FORCE ROW LEVEL SECURITY;
        ALTER TABLE {target} DISABLE ROW LEVEL SECURITY;
        """;

    // The migration statement. The verifier also creates it on a temporary probe table, so that
    // PostgreSQL deparses the expected policy the same way it deparses the deployed one.
    internal static string CreatePolicy(string target, string predicate) => $"""
        CREATE POLICY {Policy} ON {target} FOR ALL TO PUBLIC
            USING ({predicate}) WITH CHECK ({predicate});
        """;

    // Both policy clauses use this predicate. The setting name is validated and the column is
    // quoted, so the text is safe to embed in DDL.
    internal static string Predicate(string tenantColumn, string settingName, TenantColumnType type)
    {
        using var identifiers = new NpgsqlCommandBuilder();
        string column = identifiers.QuoteIdentifier(tenantColumn);
        string current = $"NULLIF(current_setting('{settingName}', true), '')";
        return type switch
        {
            TenantColumnType.Text => $"{column} COLLATE \"C\" = {current}",
            // PostgreSQL rejects COLLATE on uuid; casting the setting keeps the column's index usable.
            TenantColumnType.Uuid => $"{column} = {current}::uuid",
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
    }

    private static Selection Selected(IModel model)
    {
        return Selections.GetValue(model, Validate);

        static Selection Validate(IModel model)
        {
            var targets = SelectedTables(model).Select(selected => selected.Target).ToList();
            return new(targets.FirstOrDefault()?.Setting, targets);
        }
    }

    private static void Select(EntityTypeBuilder entity, string settingName)
    {
        if (entity.Metadata.FindAnnotation(SettingAnnotation) is not null)
            throw new InvalidOperationException("RLS is already declared for this entity.");

        if (
            entity
                .Metadata.Model.GetEntityTypes()
                .Any(other =>
                    other.FindAnnotation(SettingAnnotation)?.Value is string existing
                    && existing != settingName
                )
        )
            throw new InvalidOperationException(
                "One DbContext must use one authoritative RLS setting."
            );

        entity.HasAnnotation(SettingAnnotation, settingName);
        entity.Metadata.Model.RequireGloamingCapability(Capability);
    }

    // Validation of every selected table, shared by runtime setup, the verifier and the migration
    // scaffolding's convention. The convention runs while the model is finalizing, before type
    // mappings exist; the scaffolding checks store types on the relational table instead.
    internal static IReadOnlyList<(IReadOnlyEntityType Entity, PolicyTarget Target)> SelectedTables(
        IReadOnlyModel model,
        bool checkTypeMappings = true
    )
    {
        string? setting = null;
        var targets = new List<(IReadOnlyEntityType, PolicyTarget)>();
        foreach (var entity in model.GetEntityTypes())
        {
            if (entity.FindAnnotation(SettingAnnotation)?.Value is not string selected)
                continue;

            var property = entity.FindAnnotation(PolicyPropertyAnnotation)?.Value
                is string policyProperty
                ? ValidatePolicyProperty(entity, policyProperty)
                : ValidateOwnership(entity);
            var columnType = checkTypeMappings
                ? ColumnType(property)
                : ColumnType(property.ClrType);
            ValidateSetting(selected);
            if (setting is not null && setting != selected)
                throw new InvalidOperationException(
                    "One DbContext must use one authoritative RLS setting."
                );

            setting = selected;
            string table = entity.GetTableName()!;
            string? schema = entity.GetSchema();
            string column = property.GetColumnName(StoreObjectIdentifier.Table(table, schema))
                ?? throw new InvalidOperationException(
                    $"RLS policy property '{property.Name}' has no mapped column on table '{table}'."
                );
            targets.Add((entity, new(schema, table, column, selected, columnType)));
        }

        return targets;
    }

    private static IReadOnlyProperty ValidateOwnership(IReadOnlyEntityType entity)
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
            || !TenantOwnershipShape.IsSupported(entity)
        )
            throw new InvalidOperationException(
                "RLS requires HasTenantOwnership on an ordinary, unshared text-key or uuid-key table without converters."
            );

        return property;
    }

    private static IReadOnlyProperty ValidatePolicyProperty(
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
            || !TenantOwnershipShape.IsSupported(entity)
        )
            throw new InvalidOperationException(
                "An RLS policy requires a mapped string or Guid property without converters on an ordinary, unshared table."
            );

        return property;
    }

    // Completed-model check of the policy column for either declaration.
    private static TenantColumnType ColumnType(IReadOnlyProperty property)
    {
        var type = ColumnType(property.ClrType);
        if (
            property.GetTypeMapping().Converter is not null
            || !SupportsStoreType(type, property.GetRelationalTypeMapping().StoreTypeNameBase)
        )
            throw new InvalidOperationException(
                "RLS supports only unconverted PostgreSQL text or character varying string ownership, or uuid Guid ownership."
            );

        return type;
    }

    private static TenantColumnType ColumnType(Type clrType) =>
        (Nullable.GetUnderlyingType(clrType) ?? clrType) == typeof(Guid)
            ? TenantColumnType.Uuid
            : TenantColumnType.Text;

    internal static bool SupportsStoreType(TenantColumnType type, string storeTypeNameBase) =>
        type == TenantColumnType.Uuid
            ? storeTypeNameBase is "uuid"
            : storeTypeNameBase is "text" or "character varying" or "varchar";

    internal static string Table(string table, string? schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        if (schema is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(schema);

        using var identifiers = new NpgsqlCommandBuilder();
        return (schema is null ? "" : identifiers.QuoteIdentifier(schema) + ".")
            + identifiers.QuoteIdentifier(table);
    }

    internal static void ValidateSetting(string setting)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(setting);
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
                nameof(setting)
            );
    }
}
