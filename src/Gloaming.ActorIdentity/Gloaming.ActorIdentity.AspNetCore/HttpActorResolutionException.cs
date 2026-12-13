namespace Gloaming.ActorIdentity.AspNetCore;

/// <summary>An authenticated principal could not be mapped to an identified application actor.</summary>
/// <param name="message">The failure description.</param>
public sealed class HttpActorResolutionException(string message) : Exception(message);
