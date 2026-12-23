using System.Text.Json;
using Gloaming.Json;

namespace Gloaming.Messaging;

/// <summary>One contributor's content: a named, versioned JSON value.</summary>
public sealed class ContributionValue
{
    /// <summary>Checks the content and clones its JSON.</summary>
    /// <param name="name">Stable content contract name, admitted by
    /// <see cref="TextAdmission"/>.</param>
    /// <param name="schemaVersion">Positive version of the named contract.</param>
    /// <param name="payload">Non-null JSON admitted by <see cref="JsonAdmission"/>, as message
    /// payloads are. Its size is checked by the store that writes it.</param>
    /// <exception cref="ArgumentException">The name is blank or refused, the version is not positive
    /// or the payload is null.</exception>
    /// <exception cref="JsonException">The payload breaks an admission rule.</exception>
    public ContributionValue(string name, int schemaVersion, JsonElement payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        TextAdmission.Admit(name, nameof(name));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(schemaVersion);
        if (payload.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw new ArgumentException("A contribution requires non-null JSON.", nameof(payload));

        Name = name;
        SchemaVersion = schemaVersion;
        Payload = JsonAdmission.Admit(payload, "contribution payload");
    }

    /// <summary>Stable content contract name.</summary>
    public string Name { get; }

    /// <summary>Positive version of the named contract.</summary>
    public int SchemaVersion { get; }

    /// <summary>The content, independent of the source document's lifetime.</summary>
    public JsonElement Payload { get; }

    // JSON values are compared, not text: a database may re-render what it stores.
    internal bool HasSameContent(ContributionValue other) =>
        Name == other.Name
        && SchemaVersion == other.SchemaVersion
        && JsonElement.DeepEquals(Payload, other.Payload);
}
