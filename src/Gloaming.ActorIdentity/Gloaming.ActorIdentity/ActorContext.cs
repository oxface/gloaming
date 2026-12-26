namespace Gloaming.ActorIdentity;

/// <summary>The actor that performs an operation and, optionally, the identity that caused
/// it.</summary>
public sealed record ActorContext
{
    /// <summary>Creates the actor context of one operation.</summary>
    /// <param name="actor">The identity that performs the operation.</param>
    /// <param name="initiator">The identity that originally caused the work, when the application
    /// knows it; it grants no authority.</param>
    public ActorContext(Actor actor, Actor? initiator = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        Actor = actor;
        Initiator = initiator;
    }

    /// <summary>The identity that performs the operation, whoever initiated it.</summary>
    public Actor Actor { get; }

    /// <summary>The identity that originally caused the work, or null when none was
    /// given.</summary>
    /// <remarks>It grants no authority.</remarks>
    public Actor? Initiator { get; }
}
