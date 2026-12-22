namespace Gloaming.ActorIdentity;

/// <summary>Presence and actor-kind checks; these checks do not supply authentication or permission policy.</summary>
public static class ActorContextRequirements
{
    /// <summary>Returns the executing actor's kind and identity, or fails when it is anonymous.</summary>
    /// <remarks>Checks identity presence only; the consumer must establish trust and permission.</remarks>
    /// <param name="context">The operation's established context.</param>
    /// <returns>The executing actor, whose identity is present.</returns>
    /// <exception cref="IdentifiedActorRequiredException">The executing actor is anonymous.</exception>
    public static IdentifiedActor RequireIdentifiedActor(this ActorContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Only the anonymous actor has no identity.
        return context.Actor.Id is { } id
            ? new IdentifiedActor(context.Actor.Kind, id)
            : throw new IdentifiedActorRequiredException();
    }
}
