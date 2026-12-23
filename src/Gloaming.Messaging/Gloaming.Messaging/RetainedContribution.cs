using System.Text.Json;

namespace Gloaming.Messaging;

/// <summary>The stored values of one contribution, as a <see cref="ContributionSets{TStore}"/> step
/// reads them.</summary>
/// <param name="Name">The stored content contract name.</param>
/// <param name="SchemaVersion">The stored contract version.</param>
/// <param name="Payload">The stored JSON as text.</param>
public sealed record RetainedContribution(string Name, int SchemaVersion, string Payload)
{
    internal ContributionValue Rebuild()
    {
        try
        {
            return new(Name, SchemaVersion, JsonElement.Parse(Payload));
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            throw new InvalidDataException("The retained contribution is invalid.", error);
        }
    }
}
