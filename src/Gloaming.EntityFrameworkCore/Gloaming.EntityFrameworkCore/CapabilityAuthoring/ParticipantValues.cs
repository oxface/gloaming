using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EntityFrameworkCore.CapabilityAuthoring;

/// <summary>
/// Overrides the comparison of one property's values.
/// </summary>
/// <param name="property">The compared property.</param>
/// <param name="actual">The tracked or stored value being checked.</param>
/// <param name="expected">The value it must match.</param>
/// <returns>
/// Whether the values match, or <see langword="null"/> to use the default comparison for this
/// property.
/// </returns>
public delegate bool? PropertyComparison(IProperty property, object? actual, object? expected);

/// <summary>Compares a participant's property values with a snapshot or with stored values.</summary>
/// <remarks>
/// The default comparison treats two <see cref="JsonElement"/> values as equal only when both are
/// defined and structurally equal, two <see cref="DateTimeOffset"/> values only when their instant and
/// offset are equal, and other values through the property's value comparer. A
/// <see cref="PropertyComparison"/> override is asked first for every property.
/// </remarks>
public static class ParticipantValues
{
    /// <summary>Compares every property of <paramref name="expected"/>.</summary>
    /// <param name="actual">The values being checked, for example tracked current values.</param>
    /// <param name="expected">The values they must match, for example a snapshot cloned at staging.</param>
    /// <param name="comparison">An optional override for individual properties.</param>
    /// <returns>Whether every property matches.</returns>
    /// <exception cref="ArgumentException">The two value sets belong to different types.</exception>
    public static bool Matches(
        PropertyValues actual,
        PropertyValues expected,
        PropertyComparison? comparison = null
    ) => Compare(actual, expected, comparison, includeGenerated: true);

    /// <summary>
    /// Compares the properties of <paramref name="expected"/> whose values are never generated, ignoring
    /// generated values such as those an insert returns.
    /// </summary>
    /// <param name="actual">The values being checked, for example tracked current values.</param>
    /// <param name="expected">The values they must match, for example a snapshot cloned at staging.</param>
    /// <param name="comparison">An optional override for individual properties.</param>
    /// <returns>Whether every compared property matches.</returns>
    /// <exception cref="ArgumentException">The two value sets belong to different types.</exception>
    public static bool MatchesExceptGenerated(
        PropertyValues actual,
        PropertyValues expected,
        PropertyComparison? comparison = null
    ) => Compare(actual, expected, comparison, includeGenerated: false);

    private static bool Compare(
        PropertyValues actual,
        PropertyValues expected,
        PropertyComparison? comparison,
        bool includeGenerated
    )
    {
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentNullException.ThrowIfNull(expected);
        if (!ReferenceEquals(actual.StructuralType, expected.StructuralType))
            throw new ArgumentException(
                "Compare values of the same entity or complex type.",
                nameof(actual)
            );

        foreach (var property in expected.Properties)
        {
            if (!includeGenerated && property.ValueGenerated != ValueGenerated.Never)
                continue;

            if (!Matches(property, actual[property], expected[property], comparison))
                return false;
        }

        return true;
    }

    internal static bool Matches(
        IProperty property,
        object? actual,
        object? expected,
        PropertyComparison? comparison
    ) => comparison?.Invoke(property, actual, expected) ?? Default(property, actual, expected);

    private static bool Default(IProperty property, object? actual, object? expected) =>
        (actual, expected) switch
        {
            (JsonElement left, JsonElement right) => left.ValueKind != JsonValueKind.Undefined
                && right.ValueKind != JsonValueKind.Undefined
                && JsonElement.DeepEquals(left, right),
            (DateTimeOffset left, DateTimeOffset right) => left.EqualsExact(right),
            _ => property.GetValueComparer().Equals(actual, expected),
        };
}
