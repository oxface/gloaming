namespace Gloaming.ActorIdentity;

/// <summary>Reads the actor context of an operation scope.</summary>
public interface IActorContextAccessor
{
    /// <summary>The actor context of the current operation scope.</summary>
    /// <exception cref="InvalidOperationException">Context has not been established.</exception>
    /// <exception cref="ObjectDisposedException">The owning accessor has been disposed.</exception>
    ActorContext Current { get; }
}
