using System.ComponentModel;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Microsoft.Extensions.Configuration;

namespace Gloaming.Samples.Wholesale.Worker;

/// <summary>
/// Every setting of the Worker, under its configuration key. All are bound as text, so a value
/// that a mode does not use never stops it. Each mode asks for the values it needs before it opens
/// a connection, and a missing, blank or malformed one is refused by its key.
/// </summary>
public sealed class WorkerOptions
{
    // The version a seeded stock position is at.
    private const string SeededVersion = "2";

    public string Transport { get; set; } = WorkerModes.Broker;

    public string Role { get; set; } = WorkerModes.Run;

    /// <summary>The deployment's admitted Organizations, such as
    /// <c>AdmittedOrganizations__0=wholesale-alpha</c>.</summary>
    public string[] AdmittedOrganizations { get; set; } = [];

    /// <summary>The Organization of an operator role or an Inventory operation.</summary>
    public string? Organization { get; set; }

    public WorkerConnectionStrings ConnectionStrings { get; set; } = new();

    public string QueuePrefix { get; set; } = "wf1";

    public string? LeaseSeconds { get; set; } = "10";

    public string? StockId { get; set; }

    public string? OrderId { get; set; }

    public string? OperationId { get; set; }

    public string? FirstStockId { get; set; }

    public string? FirstVersion { get; set; } = SeededVersion;

    /// <summary>Each transport has its own default quantity.</summary>
    public string? FirstQuantity { get; set; }

    public string? SecondStockId { get; set; }

    public string? SecondVersion { get; set; } = SeededVersion;

    /// <summary>Each transport has its own default quantity.</summary>
    public string? SecondQuantity { get; set; }

    /// <summary>The Inventory operation of <c>--role inventory</c>.</summary>
    public string? Operation { get; set; }

    public string? Id { get; set; }

    public string? Input { get; set; }

    /// <summary>Binds the Worker's settings from the host configuration.</summary>
    public static WorkerOptions Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return configuration.Get<WorkerOptions>() ?? new();
    }

    /// <summary>The admitted set; an empty one is refused.</summary>
    /// <exception cref="InvalidOperationException">No Organization is configured.</exception>
    /// <exception cref="ArgumentException">A configured Organization ID is invalid.</exception>
    public AdmittedOrganizations AdmitOrganizations()
    {
        if (AdmittedOrganizations.Length == 0)
            throw Missing(nameof(AdmittedOrganizations));

        return new(AdmittedOrganizations);
    }

    /// <summary>
    /// Selects an operator role's Organization from <see cref="Organization"/>, or the first
    /// admitted Organization when the setting is absent.
    /// </summary>
    /// <param name="admitted">The deployment's admitted Organizations.</param>
    /// <exception cref="InvalidOperationException">The selected Organization is not admitted.</exception>
    public OrganizationId SelectOrganization(AdmittedOrganizations admitted)
    {
        ArgumentNullException.ThrowIfNull(admitted);

        if (Organization is null)
            return admitted.Organizations[0];

        if (!admitted.Admits(Organization))
            throw new InvalidOperationException(
                "Select an " + nameof(Organization) + " from " + nameof(AdmittedOrganizations) + "."
            );

        return new(Organization);
    }

    internal string RequireQueuePrefix() => Require(QueuePrefix, nameof(QueuePrefix));

    internal static string Require(string? value, string key) =>
        string.IsNullOrWhiteSpace(value) ? throw Missing(key) : value;

    // The configuration binder's own conversion, so a value is read as binding its type would:
    // invariant, and without thousands separators, which a decimal's TryParse accepts.
    internal static T Require<T>(string? value, string key)
        where T : struct
    {
        var converter = TypeDescriptor.GetConverter(typeof(T));
        try
        {
            return (T)converter.ConvertFromInvariantString(Require(value, key))!;
        }
        catch (Exception failure)
            when (failure is ArgumentException or FormatException or OverflowException)
        {
            throw Missing(key);
        }
    }

    private static InvalidOperationException Missing(string key) => new("Configure " + key + ".");
}
