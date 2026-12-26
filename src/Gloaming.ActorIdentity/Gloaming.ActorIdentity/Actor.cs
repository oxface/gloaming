namespace Gloaming.ActorIdentity;

/// <summary>The identity that performs an operation, or its explicit anonymous
/// designation.</summary>
/// <remarks>Naming an actor grants no permission.</remarks>
public sealed record Actor
{
    private Actor(ActorKind kind, ActorId? id)
    {
        Kind = kind;
        Id = id;
    }

    /// <summary>Whether the actor is anonymous, a human or a system.</summary>
    public ActorKind Kind { get; }

    /// <summary>The identity of a human or system actor; null for the anonymous actor.</summary>
    public ActorId? Id { get; }

    /// <summary>The anonymous actor, a deliberate designation and not a missing actor.</summary>
    public static Actor Anonymous { get; } = new(ActorKind.Anonymous, null);

    /// <summary>Creates a human actor.</summary>
    /// <remarks>Pass the application's identity of a person that it has already authenticated; this
    /// method authenticates nothing.</remarks>
    /// <param name="id">The application's key for the person.</param>
    /// <returns>The human actor.</returns>
    public static Actor Human(ActorId id)
    {
        ArgumentNullException.ThrowIfNull(id);

        return new Actor(ActorKind.Human, id);
    }

    /// <summary>Creates a system actor.</summary>
    /// <remarks>Creating it authorizes no work.</remarks>
    /// <param name="id">The application's name for the system identity.</param>
    /// <returns>The system actor.</returns>
    public static Actor System(ActorId id)
    {
        ArgumentNullException.ThrowIfNull(id);

        return new Actor(ActorKind.System, id);
    }
}
