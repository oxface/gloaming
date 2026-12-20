using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>Overrides the comparison of individual properties' values.</summary>
/// <remarks>
/// <see cref="ParticipantValues"/> and the stored reads of <see cref="StoredParticipants"/> ask the
/// override first for every compared property.
/// </remarks>
public interface IPropertyComparison
{
    /// <summary>Compares one property's values.</summary>
    /// <param name="metadata">The compared property.</param>
    /// <param name="actual">The tracked or stored value being checked.</param>
    /// <param name="expected">The value it must match.</param>
    /// <returns>
    /// Whether the values match, or <see langword="null"/> to use the default comparison for this
    /// property.
    /// </returns>
    bool? Matches(IProperty metadata, object? actual, object? expected);
}
