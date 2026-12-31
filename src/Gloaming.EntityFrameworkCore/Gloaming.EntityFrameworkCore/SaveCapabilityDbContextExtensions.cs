using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Gloaming.EntityFrameworkCore;

/// <summary>Verifies that a context runs the save capabilities that its model declares.</summary>
public static class SaveCapabilityDbContextExtensions
{
    /// <summary>
    /// Verifies that this context instance runs every save capability that its model declares.
    /// </summary>
    /// <remarks>
    /// Nothing makes this call for the application; it suits a test or a check at startup. It selects
    /// the capabilities as a save does, with every save coordinator of the context, and constructs
    /// them, but runs none. So it uses no database, and needs no tenant and no transaction beyond what
    /// the context's own constructor and model need.
    /// <para>
    /// When the model declares at least one capability, a pass means that the instance has a save
    /// coordinator with a registered capability for each declared key. When it declares none, the call
    /// passes without a save coordinator too.
    /// </para>
    /// <para>
    /// It says nothing about another instance, whose options can differ, or about a capability that
    /// the model doesn't declare. The returned keys let a test notice a missing declaration.
    /// </para>
    /// </remarks>
    /// <param name="context">The context to verify.</param>
    /// <returns>The keys of the declared capabilities, in ordinal order; empty when the model declares
    /// none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Declared capabilities are not registered, and the
    /// message lists every one with its registration; or the model declares at least one capability and
    /// the context has no save coordinator, which the message says as well. A save coordinator of an
    /// unrelated context type, a blank key, an undefined phase and two capabilities with one key end
    /// the call at once, with the message of a save. EF throws it too, for a context that it can't
    /// configure.</exception>
    public static IReadOnlyList<string> VerifySaveCapabilities(this DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Only a save coordinator caches the declarations on the shared model, as in a save.
        var declared = context
            .Model.ReadSaveCapabilities()
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .ToArray();
        ISaveCoordinator[] coordinators =
        [
            .. context
                .GetService<IDbContextOptions>()
                .FindExtension<CoreOptionsExtension>()
                ?.Interceptors?.OfType<ISaveCoordinator>()
                ?? [],
        ];

        string name = context.GetType().Name;
        if (coordinators.Length == 0 && declared.Length > 0)
            throw new InvalidOperationException(
                $"{name} has no save coordinator, so its saves run none of the capabilities that its model declares:"
                    + List(declared.Select(item => item.DescribeMissing(context.GetType())))
                    + $"\nFor options built by hand, call {nameof(SaveCoordinatorDbContextOptionsBuilderExtensions.UseGloamingSaveCoordinator)}<{name}>(provider) with the provider that holds the registrations."
            );

        string[] missing =
        [
            .. coordinators
                .SelectMany(coordinator => coordinator.FindMissing(context))
                .Order(StringComparer.Ordinal),
        ];
        if (missing.Length > 0)
            throw new InvalidOperationException(
                $"{name} lacks save capabilities that its model declares:" + List(missing)
            );

        return [.. declared.Select(item => item.Key)];
    }

    private static string List(IEnumerable<string> lines) =>
        string.Concat(lines.Select(line => "\n- " + line));
}
