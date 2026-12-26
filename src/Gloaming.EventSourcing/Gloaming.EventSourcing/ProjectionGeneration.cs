namespace Gloaming.EventSourcing;

/// <summary>One projection's output generation and the retained identity of the reducer that
/// writes it.</summary>
public sealed class ProjectionGeneration
{
    /// <summary>The most characters a projection name, generation or definition holds.</summary>
    /// <remarks>Policy, the same on every database.</remarks>
    public const int MaxIdentityLength = 256;

    /// <summary>Selects a fresh output generation and its retained reducer identity.</summary>
    /// <param name="name">Stable projection identity.</param>
    /// <param name="generation">Unique retained output and checkpoint generation, never
    /// reused.</param>
    /// <param name="definitionId">Consumer-attested compatibility identity of the reducer and its
    /// output format.</param>
    /// <exception cref="ArgumentException">A value is blank, longer than 256 characters or
    /// contains NUL.</exception>
    public ProjectionGeneration(string name, string generation, string definitionId)
    {
        Identity(name);
        Identity(generation);
        Identity(definitionId);

        Name = name;
        Generation = generation;
        DefinitionId = definitionId;
    }

    /// <summary>Stable projection identity.</summary>
    public string Name { get; }

    /// <summary>Unique retained output and checkpoint generation, never reused.</summary>
    public string Generation { get; }

    /// <summary>Consumer-attested compatibility identity of this reducer and output format.</summary>
    public string DefinitionId { get; }

    internal static void Identity(
        string value,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))]
            string? paramName = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);

        if (value.Length > MaxIdentityLength || value.Contains('\0'))
            throw new ArgumentException(
                "Use a nonempty ordinal identity of at most 256 characters without NUL.",
                paramName
            );
    }
}
