using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EntityFrameworkCore;

/// <summary>Declares and reads the save capabilities that a model requires, on the model
/// itself.</summary>
public static class SaveCapabilityModelExtensions
{
    private const string Prefix = "Gloaming:Requires:";
    private const string RequiredAnnotation = "Gloaming:RequiredCapabilities";

    /// <summary>Declares a save capability that the model requires.</summary>
    /// <param name="model">The model being built.</param>
    /// <param name="key">The capability's stable, feature-owned key.</param>
    /// <param name="registration">
    /// The service-collection call that registers the capability, such as <c>AddAuditSaveGuard</c>.
    /// A save through the save coordinator without that registration names it in its failure.
    /// </param>
    /// <returns>The same model, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="key"/> or
    /// <paramref name="registration"/> is blank.</exception>
    public static IMutableModel SetSaveCapability(
        this IMutableModel model,
        string key,
        string registration
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration);

        model.SetAnnotation(Prefix + key, registration);
        return model;
    }

    /// <summary>Returns whether the model declares the save capability.</summary>
    /// <param name="model">The context's model.</param>
    /// <param name="key">The capability's key.</param>
    /// <returns><see langword="true"/> when the model declares it.</returns>
    /// <exception cref="ArgumentException"><paramref name="key"/> is blank.</exception>
    public static bool IsSaveCapabilityRequired(this IReadOnlyModel model, string key)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        return model.FindAnnotation(Prefix + key)?.Value is string;
    }

    // The model's declarations, read once per model and cached on it as a runtime annotation.
    internal static KeyValuePair<string, string>[] RequiredSaveCapabilities(this IModel model) =>
        model.GetOrAddRuntimeAnnotationValue(
            RequiredAnnotation,
            static model => model!.ReadSaveCapabilities(),
            model
        );

    // The same declarations, read without leaving anything on the model.
    internal static KeyValuePair<string, string>[] ReadSaveCapabilities(this IModel model) =>
        [
            .. model
                .GetAnnotations()
                .Where(annotation =>
                    annotation.Name.StartsWith(Prefix, StringComparison.Ordinal)
                    && annotation.Value is string
                )
                .Select(annotation =>
                    KeyValuePair.Create(annotation.Name[Prefix.Length..], (string)annotation.Value!)
                ),
        ];

    // What a save and a verification say of a declaration whose capability is not registered.
    internal static string DescribeMissing(
        this KeyValuePair<string, string> declaration,
        Type context
    ) =>
        $"Register the '{declaration.Key}' capability for {context.Name} with services.{declaration.Value}.";
}
