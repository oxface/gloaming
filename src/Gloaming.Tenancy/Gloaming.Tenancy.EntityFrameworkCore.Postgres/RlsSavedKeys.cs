using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

// Compares the policy column of the rows that a save adds or changes with the tenant, as the
// policies do. It leaves to PostgreSQL what it can't know: a value that the database supplies, and a
// row whose key the statement doesn't contain. Under the deployed policies PostgreSQL refuses or
// doesn't find what is refused here, with two exceptions: it cuts spaces beyond the length of a
// varchar column, and EF sends nothing for a changed row that has nothing to write.
internal static class RlsSavedKeys
{
    internal static void Validate(
        DbContext context,
        IReadOnlyDictionary<IEntityType, IProperty> keys,
        string tenant
    )
    {
        var uuid = ReadUuid(tenant);
        foreach (EntityEntry entry in context.ChangeTracker.Entries())
        {
            if (
                entry.State is not (EntityState.Added or EntityState.Modified)
                || !keys.TryGetValue(entry.Metadata, out var property)
            )
                continue;

            PropertyEntry key = entry.Property(property);
            bool sent = entry.State == EntityState.Added ? IsInserted(key) : IsInUpdate(key);
            if (!sent || IsTenant(key.CurrentValue, tenant, uuid))
                continue;

            throw new InvalidOperationException(
                $"{entry.Metadata.DisplayName()}.{property.Name} differs from the current TenantId.Value, with which its row security policy compares it. Nothing was saved."
            );
        }
    }

    // EF leaves a generated property without a value out of the insert. A temporary value is
    // replaced during the save.
    private static bool IsInserted(PropertyEntry key)
    {
        IProperty property = key.Metadata;
        return property.GetBeforeSaveBehavior() == PropertySaveBehavior.Save
            && !key.IsTemporary
            && !(
                property.ValueGenerated.HasFlag(ValueGenerated.OnAdd)
                && Equals(key.CurrentValue, Unset(property))
            );
    }

    // A Guid property with a nullable field has null as its sentinel, and reads as Guid.Empty.
    private static object? Unset(IProperty property) =>
        property.Sentinel ?? (property.ClrType == typeof(Guid) ? Guid.Empty : null);

    // An update contains the key where it writes it, and where it finds the row by it.
    private static bool IsInUpdate(PropertyEntry key) =>
        key.Metadata.IsPrimaryKey()
        || (
            key.IsModified
            && !key.IsTemporary
            && key.Metadata.GetAfterSaveBehavior() == PropertySaveBehavior.Save
        );

    private static bool IsTenant(object? key, string tenant, Guid? uuid) =>
        key switch
        {
            string text => text == tenant,
            // PostgreSQL reports a tenant that it can't read as a uuid itself.
            Guid id => uuid is null || id == uuid,
            _ => false,
        };

    // PostgreSQL also takes braces, and hyphens after any group of four digits. Of what only it or
    // only this accepts, none is read as another uuid.
    private static Guid? ReadUuid(string tenant) =>
        Guid.TryParseExact(
            tenant.Trim('{', '}').Replace("-", "", StringComparison.Ordinal),
            "N",
            out var id
        )
            ? id
            : null;
}
