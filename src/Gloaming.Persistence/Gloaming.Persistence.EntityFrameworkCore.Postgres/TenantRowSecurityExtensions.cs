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
    private const string Policy = "gloaming_tenant";
    private static readonly ConditionalWeakTable<IModel, Selection> Selections = new();

    // RequiresCanonicalGuid: a uuid-owned table shares the setting, so the tenant must be the
    // canonical "D" Guid that text tables under the same setting compare exactly.
    internal sealed record Selection(string? Setting, bool RequiresCanonicalGuid);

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
        if (!Enum.IsDefined(columnType))
            throw new ArgumentOutOfRangeException(nameof(columnType));

        string target = Table(table, schema);
        using var identifiers = new NpgsqlCommandBuilder();
        string column = identifiers.QuoteIdentifier(tenantColumn);
        string current = $"NULLIF(current_setting('{settingName}', true), '')";
        // PostgreSQL rejects COLLATE on uuid; comparing uuid values keeps the column's index usable.
        string predicate =
            columnType == TenantColumnType.Uuid
                ? $"{column} = {current}::uuid"
                : $"{column} COLLATE \"C\" = {current}";
        migration.Sql(
            $"""
            ALTER TABLE {target} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {target} FORCE ROW LEVEL SECURITY;
            CREATE POLICY {Policy} ON {target} FOR ALL TO PUBLIC
                USING ({predicate}) WITH CHECK ({predicate});
            """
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

        string target = Table(table, schema);
        migration.Sql(
            $"""
            DROP POLICY {Policy} ON {target};
            ALTER TABLE {target} NO FORCE ROW LEVEL SECURITY;
            ALTER TABLE {target} DISABLE ROW LEVEL SECURITY;
            """
        );
        return migration;
    }

    internal static Selection Select(IModel model) => Selections.GetValue(model, ValidateModel);

    internal static bool IsCanonicalGuid(string value) =>
        Guid.TryParseExact(value, "D", out var parsed) && value == parsed.ToString("D");

    private static Selection ValidateModel(IModel model)
    {
        string? setting = null;
        bool requiresCanonicalGuid = false;
        foreach (var entity in model.GetEntityTypes())
        {
            if (entity.FindAnnotation(SettingAnnotation)?.Value is not string selected)
                continue;

            requiresCanonicalGuid |=
                ValidateOwnership(entity, runtime: true) == TenantColumnType.Uuid;
            ValidateSetting(selected);
            if (setting is not null && setting != selected)
                throw new InvalidOperationException(
                    "One DbContext must use one authoritative RLS setting."
                );

            setting = selected;
        }

        return new Selection(setting, requiresCanonicalGuid);
    }

    private static TenantColumnType ValidateOwnership(
        IReadOnlyEntityType entity,
        bool runtime = false
    )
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

        var columnType =
            property.ClrType == typeof(Guid) ? TenantColumnType.Uuid : TenantColumnType.Text;
        if (!runtime)
            return columnType;

        string store = property.GetRelationalTypeMapping().StoreTypeNameBase;
        if (
            property.GetTypeMapping().Converter is not null
            || !(
                columnType == TenantColumnType.Uuid
                    ? store is "uuid"
                    : store is "text" or "character varying" or "varchar"
            )
        )
            throw new InvalidOperationException(
                "RLS supports only unconverted PostgreSQL text or character varying string ownership, or uuid Guid ownership."
            );

        return columnType;
    }

    private static string Table(string table, string? schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        if (schema is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(schema);

        using var identifiers = new NpgsqlCommandBuilder();
        return (schema is null ? "" : identifiers.QuoteIdentifier(schema) + ".")
            + identifiers.QuoteIdentifier(table);
    }

    private static void ValidateSetting(string setting)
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
