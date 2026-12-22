namespace Gloaming.ActorIdentity;

/// <summary>A declared context requirement failed; consumers own failure presentation.</summary>
public sealed class IdentifiedActorRequiredException : InvalidOperationException
{
    /// <summary>Reports that the operation ran without an identified actor.</summary>
    public IdentifiedActorRequiredException()
        : base("The operation requires an identified actor.") { }
}
