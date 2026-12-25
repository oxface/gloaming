using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore;

/// <summary>Declares the save capabilities a model requires, while the model is built.</summary>
public static class SaveCapabilityModelBuilderExtensions
{
    /// <summary>Declares a save capability the model requires.</summary>
    /// <param name="model">The model being built.</param>
    /// <param name="key">The capability's stable, feature-owned key.</param>
    /// <param name="registration">
    /// The service-collection call that registers the capability, such as
    /// <c>AddAuditSaveGuard</c>. A save without that registration names it in its failure.
    /// </param>
    /// <returns>The same model builder.</returns>
    public static ModelBuilder HasSaveCapability(
        this ModelBuilder model,
        string key,
        string registration
    )
    {
        ArgumentNullException.ThrowIfNull(model);

        model.Model.HasSaveCapability(key, registration);
        return model;
    }
}
