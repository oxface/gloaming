using System.Text;
using System.Text.Json;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

// The scaffolded policy of one table: the value of the table annotation that the migration
// scaffolding stores in the model, the snapshot and migration operations. Table identity is not
// part of it, so a renamed table keeps its policy. ExemptRoles are distinct and in ordinal order;
// empty when the table declares no lane policy.
internal sealed record TenantRowSecurityPolicy(
    string Column,
    string Setting,
    TenantColumnType ColumnType,
    IReadOnlyList<string> ExemptRoles
)
{
    internal const string Annotation = "Gloaming:TenantRowSecurity";
    private static readonly string[] Properties =
    [
        "column",
        "setting",
        "columnType",
        "exemptRoles",
    ];

    internal static TenantRowSecurityPolicy From(TenantRowSecurityExtensions.PolicyTarget target) =>
        new(target.Column, target.Setting, target.ColumnType, target.ExemptRoles);

    // Role lists compare by content, so an unchanged policy emits no SQL.
    public bool Equals(TenantRowSecurityPolicy? other) =>
        other is not null
        && Column == other.Column
        && Setting == other.Setting
        && ColumnType == other.ColumnType
        && ExemptRoles.SequenceEqual(other.ExemptRoles, StringComparer.Ordinal);

    public override int GetHashCode() =>
        HashCode.Combine(Column, Setting, ColumnType, ExemptRoles.Count);

    // Fixed property order keeps the stored value stable across model builds. exemptRoles is
    // written only when the table declares some, so other tables keep their earlier value.
    internal string Serialize()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("column", Column);
            json.WriteString("setting", Setting);
            json.WriteString("columnType", ColumnTypeName(ColumnType));
            if (ExemptRoles.Count > 0)
            {
                json.WriteStartArray("exemptRoles");
                foreach (string role in ExemptRoles)
                    json.WriteStringValue(role);

                json.WriteEndArray();
            }

            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // Strict, so a value this version can't fully apply fails the migration instead of
    // generating a partial policy.
    internal static TenantRowSecurityPolicy? Parse(object? value)
    {
        if (value is null)
            return null;

        try
        {
            if (value is not string text)
                throw new FormatException("The value is not a string.");

            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (
                root.ValueKind != JsonValueKind.Object
                || !HasOnlyKnownDistinctProperties(root)
                || Text(root, "column") is not { Length: > 0 } column
                || Text(root, "setting") is not { } setting
                || Text(root, "columnType") is not { } columnType
            )
                throw new FormatException(
                    "Expected exactly column, setting and columnType, and optionally exemptRoles."
                );

            TenantRowSecurityExtensions.ValidateSetting(setting, nameof(setting));
            return new(
                column,
                setting,
                columnType switch
                {
                    "text" => TenantColumnType.Text,
                    "uuid" => TenantColumnType.Uuid,
                    _ => throw new FormatException($"Unknown columnType '{columnType}'."),
                },
                ExemptRolesOf(root)
            );
        }
        catch (Exception exception)
            when (exception is FormatException or JsonException or ArgumentException)
        {
            throw new InvalidOperationException(
                $"The {Annotation} annotation value is not a tenant row security policy this version supports: {exception.Message}",
                exception
            );
        }
    }

    private static bool HasOnlyKnownDistinctProperties(JsonElement root)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return root.EnumerateObject()
            .All(property => Properties.Contains(property.Name) && seen.Add(property.Name));
    }

    // A stored list holds at least one role; the declaration's own validation applies, and the
    // roles are put in ordinal order.
    private static string[] ExemptRolesOf(JsonElement root)
    {
        if (!root.TryGetProperty("exemptRoles", out var roles))
            return [];

        if (
            roles.ValueKind != JsonValueKind.Array
            || roles.GetArrayLength() == 0
            || roles.EnumerateArray().Any(role => role.ValueKind != JsonValueKind.String)
        )
            throw new FormatException("Expected exemptRoles to be a non-empty array of strings.");

        return TenantRowSecurityExtensions.ValidateExemptRoles(
            [.. roles.EnumerateArray().Select(role => role.GetString()!)],
            "exemptRoles"
        );
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string ColumnTypeName(TenantColumnType type) =>
        type switch
        {
            TenantColumnType.Text => "text",
            TenantColumnType.Uuid => "uuid",
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
}
