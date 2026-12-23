using System.Net.Http.Json;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

// A signed-in caller with the antiforgery pair that every write needs.
internal sealed record ProtectedSession(
    string AuthenticationCookie,
    string AntiforgeryCookie,
    string RequestToken
)
{
    internal HttpRequestMessage Request<T>(HttpMethod method, string path, T body)
    {
        var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Cookie", AuthenticationCookie + "; " + AntiforgeryCookie);
        request.Headers.Add("X-CSRF-TOKEN", RequestToken);
        return request;
    }
}
