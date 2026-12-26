namespace Gloaming.EventSourcing;

/// <summary>One output generation of a projection and the identifier of the reducer that writes
/// it.</summary>
public sealed class ProjectionGeneration
{
    /// <summary>The most characters a projection name, generation or definition holds.</summary>
    /// <remarks>Policy, the same on every database.</remarks>
    public const int MaxIdentityLength = 256;

    /// <summary>Names a projection's output generation and the definition of the reducer that
    /// writes it.</summary>
    /// <param name="name">The projection name.</param>
    /// <param name="generation">The name of one output generation and its checkpoint, never
    /// reused.</param>
    /// <param name="definitionId">The consumer's identifier of the reducer and its output format; a
    /// generation whose checkpoint holds another one refuses the turn.</param>
    /// <exception cref="ArgumentException">A value is blank, longer than 256 characters or contains
    /// NUL.</exception>
    public ProjectionGeneration(string name, string generation, string definitionId)
    {
        Identity(name);
        Identity(generation);
        Identity(definitionId);

        Name = name;
        Generation = generation;
        DefinitionId = definitionId;
    }

    /// <summary>The projection name.</summary>
    public string Name { get; }

    /// <summary>The name of the output generation and its checkpoint.</summary>
    public string Generation { get; }

    /// <summary>The consumer's identifier of the reducer and its output format.</summary>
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
