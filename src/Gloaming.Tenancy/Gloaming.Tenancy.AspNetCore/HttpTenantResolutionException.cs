namespace Gloaming.Tenancy.AspNetCore;

/// <summary>A request's tenant candidate is invalid, or no tenant context was resolved.</summary>
/// <remarks>The application chooses how to present the failure.</remarks>
public sealed class HttpTenantResolutionException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">The failure description.</param>
    public HttpTenantResolutionException(string message)
        : base(message) { }
}
