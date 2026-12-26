namespace Gloaming.ActorIdentity;

/// <summary>An operation that requires an identified actor ran with the anonymous one.</summary>
/// <remarks>The application decides how to present the failure.</remarks>
public sealed class IdentifiedActorRequiredException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public IdentifiedActorRequiredException()
        : base("The operation requires an identified actor.") { }
}
