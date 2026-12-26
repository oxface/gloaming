namespace Gloaming.ActorIdentity;

/// <summary>Checks that an actor context has an identified actor.</summary>
/// <remarks>The check supplies neither authentication nor permission.</remarks>
public static class ActorContextRequirements
{
    /// <summary>Returns the context's actor with its identity, and throws when it is
    /// anonymous.</summary>
    /// <remarks>It checks that an identity is present; the application establishes trust and
    /// permission.</remarks>
    /// <param name="context">The operation's actor context.</param>
    /// <returns>The actor, whose identity is present.</returns>
    /// <exception cref="IdentifiedActorRequiredException">The actor is anonymous.</exception>
    public static IdentifiedActor RequireIdentifiedActor(this ActorContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Only the anonymous actor has no identity.
        return context.Actor.Id is { } id
            ? new IdentifiedActor(context.Actor.Kind, id)
            : throw new IdentifiedActorRequiredException();
    }
}
