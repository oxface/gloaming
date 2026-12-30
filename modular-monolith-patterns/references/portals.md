# Portals

A portal is one browser application for one group of people, in `src/portals/<portal>`. Portals
share a backend host while they are inside the same trust boundary, and never across one.

## One backend host per trust boundary

The trust boundary changes when:

- the people differ, for example customers and staff;
- the identity provider differs;
- a break-in on one side must not reach the other.

A different team or screen design is not a reason for a second host. For example, customers use a
shop and an account portal, and staff have their own:

```text
src/portals/shop/     customers  ->  src/<Application>.Server/
src/portals/account/  customers  ->  src/<Application>.Server/
src/portals/staff/    staff      ->  src/portals/<Application>.Staff.Server/
```

The shop has no endpoint that only staff may use, so a missing permission check there cannot expose
one. [Application structure](structure.md#where-hosts-go) says why each host is where it is.

| | Portals in the same boundary | A separate boundary |
| --- | --- | --- |
| Backend host | One; its endpoints are grouped and documented per portal | Its own, with only its own endpoints |
| OIDC client | One | Its own |
| Cookie names and protection keys | The host's | Its own |
| Database roles | The host's [role per module](data-ownership.md#a-schema-and-a-role-per-module) | Its own |
| Hostname | The application's choice | Its own |
| Modules, Contracts, UI packages | Shared | Shared |
| Login code | Shared | [The code is shared](#share-login-code-between-hosts), its settings are not |

Both hosts call the same module Contracts, and the module still checks the caller's authority. A
separate host limits what can be reached; it does not replace that check.

## Identity provider

Any OpenID Connect provider works; the host uses only the native handler. The provider's side, its
clients, redirect addresses, users and roles, is the identity configuration. Keep it per
environment, with a client of its own for each boundary.

Gloaming's own sample uses [Logto](https://docs.logto.io/logto-oss) locally. Its
[AppHost](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/AppHost/README.md#local-identity-provider)
starts it and creates the client and the users without a manual step.

## Session cookie

The backend is the OIDC client, and scripts in the browser never see a token.
[RFC 10017](https://www.rfc-editor.org/rfc/rfc10017#section-6.1) strongly recommends this
arrangement for business applications. The browser holds a cookie that is:

- `Secure` and `HttpOnly`;
- without `Domain`, with `Path=/` and a name that starts with `__Host-`. A browser refuses a cookie
  with [that prefix](https://datatracker.ietf.org/doc/draft-ietf-httpbis-layered-cookies/) unless it is
  `Secure` and has exactly this path and no domain, so another subdomain cannot set it;
- `SameSite=Lax`, so that a link from another site arrives signed in. With `Strict`, which the RFC
  prefers, it arrives signed out. The protection comes from the check below, not from this value.

The RFC names the stricter prefix `__Host-Http-`, which also refuses a cookie that a script sets. Not
every browser enforces it; MDN lists
[which ones do](https://developer.mozilla.org/en-US/docs/Web/HTTP/Reference/Headers/Set-Cookie#browser_compatibility).
A browser that knows only `__Host-` still applies the `__Host-` rules, because the name starts the
same.

`Secure` and `__Host-` need HTTPS at the browser, and with `SecurePolicy.Always` the host must see
the request as HTTPS too. Behind a proxy that ends TLS, issuing or checking an antiforgery token
answers 500 until the host trusts the proxy's forwarded headers. Use HTTPS locally as well: browsers
make an exception for
[`Secure` cookies on `http://localhost`](https://developer.mozilla.org/en-US/docs/Web/HTTP/Reference/Headers/Set-Cookie#secure),
but Safari only
[from version 27](https://developer.apple.com/documentation/safari-release-notes/safari-27-release-notes).

## Cross-site requests

Check every changing request explicitly. Two protections look sufficient and are not:

- **`SameSite` does not separate subdomains.** `app.example.com` and `staff.example.com` are the
  same site, so a page on one can send a request with the other's cookie, even a `Strict` one.
- **The automatic check in .NET 11 does not refuse JSON requests.** It
  [looks only at endpoints](https://learn.microsoft.com/en-us/aspnet/core/security/anti-request-forgery)
  that take a form or ask for the check. Even there it only records a verdict, which code that reads
  a form enforces. An ordinary JSON endpoint gets no verdict, so do not build your own check on it.
  A cross-site JSON request that arrives still runs. So does a `POST` without a body, which a
  browser sends without a CORS preflight.

Put the check on the group, so that a new endpoint in the group cannot miss it. A changing endpoint
outside the group, such as [sign-out](#sign-in-and-sign-out), checks the token itself.

```csharp
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "__Host-staff";
        options.Cookie.Path = "/";
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Lax;
    });
builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name = "__Host-staff-csrf";
    options.Cookie.Path = "/";
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.HeaderName = "X-CSRF-TOKEN";
});

// ...

var api = app.MapGroup("/api").RequireAuthorization();
api.AddEndpointFilter(async (context, next) =>
{
    var antiforgery = context.HttpContext.RequestServices.GetRequiredService<IAntiforgery>();
    // GET, HEAD, OPTIONS and TRACE are always valid, so they must not change anything.
    return await antiforgery.IsRequestValidAsync(context.HttpContext)
        ? await next(context)
        : TypedResults.Problem(statusCode: 400, title: "Antiforgery validation failed.");
});
```

The portal reads the token from a `GET` endpoint of the same origin and sends it in the header.

In Wholesale,
[`ValidateAntiforgeryFilter`](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/Api/HttpIntegration/ValidateAntiforgeryFilter.cs)
is a compiled example of the check. Each changing endpoint adds it, sign-out included, and
[`ProfileTests`](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/Tests/Api/ProfileTests.cs)
shows for one of them that a missing or invalid token never reaches the module. The sample has one
HTTP host, and its cookie names have no prefix.

## Several portals on localhost

Cookies [ignore the port](https://www.rfc-editor.org/rfc/rfc6265#section-8.5), so all hosts on
`localhost` receive each other's cookies. Give each host its own names for the session and the
antiforgery cookie. With the same name, signing in to one portal signs the person out of the other.

## Share login code between hosts

With one backend host, the login setup is part of that host. From the second host on, put the
cookie, OIDC and antiforgery setup of this page in one small project,
`src/<Application>.PortalLogin/`, which only hosts reference. It is the application's own code, not
a Gloaming package.

Each host passes its own cookie names, OIDC client and [keys](#protection-keys), so customers and
staff share code but never a session:

```csharp
// In <Application>.PortalLogin:
public static IDataProtectionBuilder AddPortalLogin(
    this WebApplicationBuilder builder, string cookieName, IConfigurationSection oidc)
{
    // ... the setup from this page, with cookieName, cookieName + "-csrf" and oidc ...
    return builder.Services.AddDataProtection().SetApplicationName(cookieName);
}

// In the staff host, which then gives `keys` a store of its own:
var keys = builder.AddPortalLogin("__Host-staff", builder.Configuration.GetSection("Oidc"));
```

Different cookie names do not separate two hosts by themselves. If both use the same keys and the
same application name, a customer's cookie, renamed, is a valid session at the staff host.

The portals' half of the login code has
[a package of its own](dotnet-react-vite.md#share-login-code-from-the-second-portal-on).

## Serving and API responses

Let Vite serve the SPA in development. Proxy `/api`, `/auth`, `/signin-oidc`,
`/signout-callback-oidc` and `/signout-oidc` to the backend HTTPS endpoint. Preserve the public
frontend Host (`changeOrigin: false`) so native OIDC constructs the intended callbacks. A local
development-certificate exception belongs only to that development proxy. The backend serves
API/auth endpoints; remove SPA static-file middleware and `MapFallbackToFile("index.html")`
for this topology. Production serving, ingress and forwarded-header trust require their own
configuration and checks.

Keep browser API calls same-origin. Return API 401/403 responses without browser-login redirects;
navigate to login deliberately. Put generic HTTP filters in host HTTP infrastructure and use native
local-return URL validation. Application modules keep business authorization.

## Sign-in and sign-out

Use authorization-code OIDC with PKCE. When the selected provider needs an ID token for
RP-initiated logout, retain only that token in the encrypted authentication ticket. Inside
the native `AddOpenIdConnect` options, compose this with any existing validated-token event:

```csharp
options.ResponseType = "code";
options.UsePkce = true;
options.SaveTokens = false;
options.Events.OnTokenValidated = context =>
{
    var idToken = context.TokenEndpointResponse?.IdToken ?? context.ProtocolMessage.IdToken;
    if (!string.IsNullOrEmpty(idToken))
    {
        context.Properties!.StoreTokens([
            new AuthenticationToken { Name = "id_token", Value = idToken },
        ]);
    }

    return Task.CompletedTask;
};
```

Map logout to both schemes, using the same `"oidc"` name supplied to `AddOpenIdConnect`:

```csharp
app.MapPost("/auth/logout", async (HttpContext context, IAntiforgery antiforgery) =>
    {
        await antiforgery.ValidateRequestAsync(context);

        return Results.SignOut(
            new AuthenticationProperties { RedirectUri = "/" },
            [CookieAuthenticationDefaults.AuthenticationScheme, "oidc"]);
    })
    .RequireAuthorization()
    .AllowTenantless()
    .ExcludeFromDescription();
```

These excerpts use `Microsoft.AspNetCore.Authentication`, its `.Cookies` namespace,
`Microsoft.AspNetCore.Antiforgery` and `Gloaming.Tenancy.AspNetCore`, with native authentication
and antiforgery already registered. The browser submits the native antiforgery form token or
configured header. Configure the provider's callback/logout registrations and map validation
failures to the application's 400 problem response. Access and refresh tokens remain unstored;
keeping identity claims alone does not supply the provider's logout token hint. Follow the
[native OIDC composition guide](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/configure-oidc-web-authentication).

These excerpts compile, but were not run against a provider. Wholesale does the same, and its
[sign-out test](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/SystemTests/BrowserTests.SignOut.cs)
shows that both the application's and Logto's sessions end. The sample differs in two points: its
endpoint filter checks the token and answers 400, and its test posts a form instead of calling
`fetch`, because the browser has to navigate to the provider.

## Protection keys

Persist native Data Protection keys in Azurite locally and provision its container before the
backend starts. Replicas of one application/environment share the intended keyring/application
discriminator; independently trusted hosts and environments have separate rings. Configure
production storage access and key wrapping separately. Ephemeral keys are an explicit isolated
test or schema-generation choice. Schema generation must not relax normal runtime configuration.

Done: an actual browser completes login/callback, a protected operation and provider logout
through the frontend origin; local restart preserves the signed-in cookie.
Every changing endpoint refuses a request without the token, also one without a body. No host
answers the endpoints of another trust boundary.
