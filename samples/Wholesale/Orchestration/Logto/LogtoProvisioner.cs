using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Orchestration.Logto;

// Creates what the sample needs through Logto's Management API. It runs on every AppHost start and
// the database outlives the graph, so each step reuses what an earlier start created.
internal sealed partial class LogtoProvisioner(string endpoint, string admin, ILogger logger)
    : IDisposable
{
    public const string AlphaId = "20000000-0000-0000-0000-000000000001";
    public const string BetaId = "20000000-0000-0000-0000-000000000002";
    private const string UnmappedId = "20000000-0000-0000-0000-000000000003";
    private const string ClientName = "wholesale-bff";
    private const string RoleName = "wholesale-manager";

    private readonly HttpClient _http = new() { BaseAddress = new Uri(endpoint) };

    // Logto's seed creates the machine application 'm-default' with a random secret, and nothing
    // but its database tells that secret. This read is the only direct use of Logto's tables. It
    // goes with the first release after 1.47.0 that has the documented way,
    // `db seed --management-api-credentials-file`: https://github.com/logto-io/logto/issues/5202
    public async Task SignInAsync(string database, CancellationToken cancellation)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(cancellation);
        await using var command = new NpgsqlCommand(
            "SELECT secret FROM applications WHERE tenant_id = 'admin' AND id = 'm-default'",
            connection
        );
        string secret = (string?)await command.ExecuteScalarAsync(cancellation)
            ?? throw new InvalidOperationException("Logto has no 'm-default' application.");

        // The admin server issues the tokens for the other server's Management API.
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{admin}/oidc/token")
        {
            Content = new FormUrlEncodedContent([
                new("grant_type", "client_credentials"),
                new("client_id", "m-default"),
                new("client_secret", secret),
                new("resource", "https://default.logto.app/api"),
                new("scope", "all"),
            ]),
        };
        JsonElement token = await SendAsync(request, cancellation);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            token.GetProperty("access_token").GetString()
        );
    }

    public async Task<LogtoClient> ProvisionAsync(
        string application,
        string userPassword,
        CancellationToken cancellation
    )
    {
        // Closes registration, and drops the logo that the sign-in page loads from logto.io. Logto's
        // seed already signs users in by user name and password.
        await SendAsync(
            HttpMethod.Patch,
            "/api/sign-in-exp",
            new { signInMode = "SignIn", branding = new { } },
            cancellation
        );
        await EnsureUserAsync(AlphaId, "alpha", userPassword, cancellation);
        await EnsureUserAsync(BetaId, "beta", userPassword, cancellation);
        await EnsureUserAsync(UnmappedId, "unmapped", userPassword, cancellation);

        string role = await FindIdAsync($"/api/roles?search={RoleName}", RoleName, cancellation)
            ?? ReadId(
                await SendAsync(
                    HttpMethod.Post,
                    "/api/roles",
                    new { name = RoleName, description = "Shows a role claim in Wholesale." },
                    cancellation
                )
            );
        // Logto ignores a role that the user already has.
        await SendAsync(
            HttpMethod.Post,
            $"/api/users/{AlphaId}/roles",
            new { roleIds = new[] { role } },
            cancellation
        );
        return await EnsureClientAsync(application, cancellation);
    }

    public void Dispose() => _http.Dispose();

    private async Task EnsureUserAsync(
        string id,
        string username,
        string password,
        CancellationToken cancellation
    )
    {
        using (var existing = await _http.GetAsync($"/api/users/{id}", cancellation))
        {
            if (existing.StatusCode != HttpStatusCode.NotFound)
            {
                existing.EnsureSuccessStatusCode();

                return;
            }
        }

        await SendAsync(
            HttpMethod.Post,
            "/api/users",
            new
            {
                id,
                username,
                password,
                name = username,
                // Unique in Logto, also for the account that Wholesale does not know.
                primaryEmail = $"{username}@example.test",
            },
            cancellation
        );
    }

    private async Task<LogtoClient> EnsureClientAsync(
        string application,
        CancellationToken cancellation
    )
    {
        var oidcClientMetadata = new
        {
            redirectUris = new[] { $"{application}/signin-oidc" },
            postLogoutRedirectUris = new[] { $"{application}/signout-callback-oidc" },
        };
        string? id = await FindIdAsync("/api/applications", ClientName, cancellation);
        if (id is null)
        {
            id = ReadId(
                await SendAsync(
                    HttpMethod.Post,
                    "/api/applications",
                    new
                    {
                        name = ClientName,
                        type = "Traditional",
                        oidcClientMetadata,
                    },
                    cancellation
                )
            );
        }
        else
        {
            // The API's port differs on each AppHost start, so an existing client gets it anew.
            await SendAsync(
                HttpMethod.Patch,
                $"/api/applications/{id}",
                new { oidcClientMetadata },
                cancellation
            );
        }

        JsonElement secrets = await SendAsync(
            HttpMethod.Get,
            $"/api/applications/{id}/secrets",
            null,
            cancellation
        );
        return new LogtoClient(id, secrets[0].GetProperty("value").GetString()!);
    }

    private async Task<string?> FindIdAsync(
        string path,
        string name,
        CancellationToken cancellation
    )
    {
        JsonElement found = await SendAsync(HttpMethod.Get, path, null, cancellation);
        return found
            .EnumerateArray()
            .Where(item => item.GetProperty("name").GetString() == name)
            .Select(ReadId)
            .FirstOrDefault();
    }

    private static string ReadId(JsonElement item) => item.GetProperty("id").GetString()!;

    private async Task<JsonElement> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellation
    )
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = JsonContent.Create(body);

        return await SendAsync(request, cancellation);
    }

    private async Task<JsonElement> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellation
    )
    {
        using HttpResponseMessage response = await _http.SendAsync(request, cancellation);
        string text = await response.Content.ReadAsStringAsync(cancellation);
        LogCall(logger, request.Method, request.RequestUri!, (int)response.StatusCode);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Logto answered {request.Method} {request.RequestUri} with {(int)response.StatusCode}: {text}"
            );

        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    [LoggerMessage(LogLevel.Information, "{Method} {Uri} returned {Status}.")]
    private static partial void LogCall(ILogger logger, HttpMethod method, Uri uri, int status);

    [LoggerMessage(LogLevel.Error, "Logto provisioning failed.")]
    public static partial void LogFailure(ILogger logger, Exception error);
}
