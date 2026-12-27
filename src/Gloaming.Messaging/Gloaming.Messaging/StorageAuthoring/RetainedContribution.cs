using System.Text.Json;

namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>The stored values of one contribution, as a <see cref="ContributionSets{TStore}"/> step
/// reads them.</summary>
/// <param name="Name">The stored content contract name.</param>
/// <param name="SchemaVersion">The stored contract version.</param>
/// <param name="Payload">The stored JSON as text.</param>
public sealed record RetainedContribution(string Name, int SchemaVersion, string Payload)
{
    /// <summary>Names the contribution's contract without its payload.</summary>
    /// <returns>The contract name and version.</returns>
    public override string ToString() =>
        $"{nameof(RetainedContribution)} {{ {nameof(Name)} = {Name}, {nameof(SchemaVersion)} = {SchemaVersion} }}";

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
