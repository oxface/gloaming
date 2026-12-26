namespace Gloaming.ActorIdentity;

/// <summary>The kind of an actor: anonymous, human or system.</summary>
/// <remarks>Zero is not a valid value.</remarks>
public enum ActorKind
{
    /// <summary>Deliberately anonymous work, subject to the application's policy.</summary>
    Anonymous = 1,

    /// <summary>A person whom the application has authenticated and resolved to its
    /// identity.</summary>
    Human = 2,

    /// <summary>A system identity that the application names, such as a worker.</summary>
    System = 3,
}
