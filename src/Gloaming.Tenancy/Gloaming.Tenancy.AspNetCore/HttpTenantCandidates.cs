using System.Net;
using Microsoft.AspNetCore.Http;

namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Extracts an unverified tenant candidate from a request.</summary>
/// <remarks>Neither method looks up a tenant or decides whether the caller may work in
/// it.</remarks>
public static class HttpTenantCandidates
{
    // The longest host name that DNS can carry, in ASCII octets and without the terminal dot.
    private const int MaxHostNameLength = 253;

    // The longest label of a host name in ASCII octets, which DNS sets.
    private const int MaxDnsLabelLength = 63;

    /// <summary>Returns the single subdomain label that the request's host has beneath the base
    /// domain.</summary>
    /// <remarks>Hosts are compared without regard to case or a terminal dot.</remarks>
    /// <param name="context">The request.</param>
    /// <param name="baseDomain">The base domain, as an ASCII DNS name such as
    /// <c>example.com</c>.</param>
    /// <returns>The label in lower case, or null when the host is the base domain itself.</returns>
    /// <exception cref="ArgumentException"><paramref name="baseDomain"/> is blank, is an IP address
    /// or is not an ASCII DNS name.</exception>
    /// <exception cref="HttpTenantResolutionException">The host is neither the base domain nor one
    /// label beneath it.</exception>
    public static string? FromSubdomain(HttpContext context, string baseDomain)
    {
        ArgumentNullException.ThrowIfNull(context);

        string domain = ValidateBaseDomain(baseDomain);

        string host = WithoutTerminalDot(AsciiHost(context.Request));
        if (IsDnsName(host) && !IPAddress.TryParse(host, out _))
        {
            if (host.Equals(domain, StringComparison.OrdinalIgnoreCase))
                return null;

            string suffix = "." + domain;
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                string candidate = host[..^suffix.Length];
                if (IsDnsLabel(candidate))
                    return candidate.ToLowerInvariant();
            }
        }

        throw InvalidHost();
    }

    private static string AsciiHost(HttpRequest request)
    {
        // The framework decodes only a lower-case "xn--", so the header is lower-cased first. The
        // decoding only rejects undecodable punycode: what is encoded is the host as sent, which
        // leaves an ASCII host unchanged.
        try
        {
            string sent = new HostString(request.Headers.Host.ToString().ToLowerInvariant()).Host;
            _ = HostString.FromUriComponent(sent);

            return new HostString(sent).ToUriComponent();
        }
        catch (ArgumentException)
        {
            throw InvalidHost();
        }
    }

    private static HttpTenantResolutionException InvalidHost() =>
        new("The host must be the configured base domain or one tenant label beneath it.");

    internal static string ValidateBaseDomain(string baseDomain)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDomain);

        string domain = WithoutTerminalDot(baseDomain);
        if (!IsDnsName(domain) || IPAddress.TryParse(domain, out _))
            throw new ArgumentException("Configure an ASCII DNS base domain.", nameof(baseDomain));

        return domain;
    }

    private static string WithoutTerminalDot(string value) =>
        value.EndsWith('.') ? value[..^1] : value;

    private static bool IsDnsName(string value) =>
        value.Length is > 0 and <= MaxHostNameLength && value.Split('.').All(IsDnsLabel);

    private static bool IsDnsLabel(string value) =>
        value.Length is > 0 and <= MaxDnsLabelLength
        && char.IsAsciiLetterOrDigit(value[0])
        && char.IsAsciiLetterOrDigit(value[^1])
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');

    /// <summary>Returns a named route value as the tenant candidate, exactly as routed.</summary>
    /// <param name="context">The request.</param>
    /// <param name="routeValueName">The name of the route value.</param>
    /// <returns>The value, or null when the request has no such route value.</returns>
    /// <exception cref="ArgumentException"><paramref name="routeValueName"/> is blank.</exception>
    /// <exception cref="HttpTenantResolutionException">The route value is not a string, or is
    /// blank.</exception>
    public static string? FromRoute(HttpContext context, string routeValueName)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeValueName);

        if (
            !context.Request.RouteValues.TryGetValue(routeValueName, out object? value)
            || value is null
        )
            return null;

        return value is string candidate && !string.IsNullOrWhiteSpace(candidate)
            ? candidate
            : throw new HttpTenantResolutionException(
                "The tenant route candidate must be a nonblank string."
            );
    }
}
