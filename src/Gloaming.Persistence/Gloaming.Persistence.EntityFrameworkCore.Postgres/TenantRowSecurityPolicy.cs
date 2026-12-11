using System.Text;
using System.Text.Json;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

// The scaffolded policy of one table: the value of the table annotation that the migration
// scaffolding stores in the model, the snapshot and migration operations. Table identity is not
// part of it, so a renamed table keeps its policy.
internal sealed record TenantRowSecurityPolicy(
    string Column,
    string Setting,
    TenantColumnType ColumnType
)
{
    internal const string Annotation = "Gloaming:TenantRowSecurity";

    internal static TenantRowSecurityPolicy From(TenantRowSecurityExtensions.PolicyTarget target) =>
        new(target.Column, target.Setting, target.ColumnType);

    // Fixed property order keeps the stored value stable across model builds.
    internal string Serialize()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("column", Column);
            json.WriteString("setting", Setting);
            json.WriteString("columnType", ColumnTypeName(ColumnType));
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
                || root.EnumerateObject().Count() != 3
                || Text(root, "column") is not { Length: > 0 } column
                || Text(root, "setting") is not { } setting
                || Text(root, "columnType") is not { } columnType
            )
                throw new FormatException("Expected exactly column, setting and columnType.");

            TenantRowSecurityExtensions.ValidateSetting(setting);
            return new(
                column,
                setting,
                columnType switch
                {
                    "text" => TenantColumnType.Text,
                    "uuid" => TenantColumnType.Uuid,
                    _ => throw new FormatException($"Unknown columnType '{columnType}'."),
                }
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
