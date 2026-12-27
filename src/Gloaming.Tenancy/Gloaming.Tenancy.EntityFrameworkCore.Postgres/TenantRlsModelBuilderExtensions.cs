using Microsoft.EntityFrameworkCore;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

/// <summary>Declares the tenant setting that PostgreSQL tenant row security uses.</summary>
/// <remarks><see cref="TenantRlsEntityTypeBuilderExtensions"/> selects the tables.</remarks>
public static class TenantRlsModelBuilderExtensions
{
    /// <summary>Declares the name of the context's tenant setting, which every selected table's
    /// policy reads.</summary>
    /// <remarks>It selects no table by itself; a later call replaces the name.</remarks>
    /// <param name="model">The context's model.</param>
    /// <param name="settingName">A qualified lowercase PostgreSQL custom setting name, such as
    /// <c>app.tenant_id</c>.</param>
    /// <returns>The same model builder, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="settingName"/> is blank or not such a
    /// name.</exception>
    public static ModelBuilder HasRlsSetting(this ModelBuilder model, string settingName)
    {
        ArgumentNullException.ThrowIfNull(model);
        TenantRlsMetadata.ValidateSetting(settingName, nameof(settingName));

        model.HasAnnotation(TenantRlsMetadata.SettingAnnotation, settingName);
        return model;
    }
}
