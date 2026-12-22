namespace Gloaming.Tenancy.AspNetCore;

/// <summary>HTTP tenant selection/resolution failed; the consumer chooses failure presentation.</summary>
public sealed class HttpTenantResolutionException : Exception
{
    /// <summary>Reports a failed selection or resolution.</summary>
    /// <param name="message">The failure description.</param>
    public HttpTenantResolutionException(string message)
        : base(message) { }
}
