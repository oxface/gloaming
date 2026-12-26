namespace Gloaming.ActorIdentity;

/// <summary>Sets the actor context of an operation scope, once.</summary>
public interface IActorContextInitializer
{
    /// <summary>Sets the scope's actor context.</summary>
    /// <param name="context">The operation's actor context.</param>
    /// <exception cref="ArgumentNullException">Context is null.</exception>
    /// <exception cref="InvalidOperationException">Context was already established.</exception>
    /// <exception cref="ObjectDisposedException">The owning accessor has been disposed.</exception>
    void Initialize(ActorContext context);
}
