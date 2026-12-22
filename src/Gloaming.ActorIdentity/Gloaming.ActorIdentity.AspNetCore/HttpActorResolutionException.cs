namespace Gloaming.ActorIdentity.AspNetCore;

/// <summary>An authenticated principal could not be mapped to an identified application actor.</summary>
public sealed class HttpActorResolutionException : Exception
{
    /// <summary>Reports a principal that maps to no actor.</summary>
    /// <param name="message">The failure description.</param>
    public HttpActorResolutionException(string message)
        : base(message) { }
}
