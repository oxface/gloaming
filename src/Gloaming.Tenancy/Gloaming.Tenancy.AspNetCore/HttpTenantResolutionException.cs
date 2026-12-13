namespace Gloaming.Tenancy.AspNetCore;

/// <summary>HTTP tenant selection/resolution failed; the consumer chooses failure presentation.</summary>
/// <param name="message">The failure description.</param>
public sealed class HttpTenantResolutionException(string message) : Exception(message);
