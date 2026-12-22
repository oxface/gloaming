namespace Gloaming.ActorIdentity;

/// <summary>A human or system actor that passed the identity requirement; it conveys no permission.</summary>
public sealed record IdentifiedActor
{
    internal IdentifiedActor(ActorKind kind, ActorId id)
    {
        Kind = kind;
        Id = id;
    }

    /// <summary>Whether this is a human application identity or a system identity; never anonymous.</summary>
    public ActorKind Kind { get; }

    /// <summary>The actor's opaque canonical identity.</summary>
    public ActorId Id { get; }
}
