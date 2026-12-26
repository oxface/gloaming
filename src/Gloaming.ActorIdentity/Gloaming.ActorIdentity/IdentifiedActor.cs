namespace Gloaming.ActorIdentity;

/// <summary>A human or system actor whose identity is known to be present.</summary>
/// <remarks>It states who acts, not that the work is trusted or permitted.</remarks>
public sealed record IdentifiedActor
{
    internal IdentifiedActor(ActorKind kind, ActorId id)
    {
        Kind = kind;
        Id = id;
    }

    /// <summary>Whether the actor is a human or a system; never anonymous.</summary>
    public ActorKind Kind { get; }

    /// <summary>The actor's identity.</summary>
    public ActorId Id { get; }
}
