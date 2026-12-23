using Aspire.Hosting.ApplicationModel;
using Gloaming.Samples.Wholesale.AppHost;
using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);
var password = builder.AddParameter("postgres-password", secret: true);
var postgres = builder
    .AddPostgres("postgres", password: password)
    .WithPinnedImage(
        "postgres:18.6@sha256:e3d24f6906d0760bf4da0dae872415391ededefad23fd471c47dc53b0ddf3c42"
    );
if (builder.Configuration.GetValue("LocalDevelopment:UseDataVolume", true))
    postgres.WithDataVolume();
var database = postgres.AddDatabase("wholesale", "wholesale");

// The API runs only on two restricted logins. Their passwords are separate secret parameters;
// the API escapes them with Npgsql's builder. Only the finite setup holds the owner credential.
var accessPassword = builder.AddParameter("access-runtime-password", secret: true);
var salesPassword = builder.AddParameter("sales-runtime-password", secret: true);
var endpoint = postgres.Resource.PrimaryEndpoint;
var access = builder.AddConnectionString(
    "access-runtime",
    ReferenceExpression.Create(
        $"Host={endpoint.Property(EndpointProperty.Host)};Port={endpoint.Property(EndpointProperty.Port)};Database=wholesale;Username=wholesale_access"
    )
);
var sales = builder.AddConnectionString(
    "sales-runtime",
    ReferenceExpression.Create(
        $"Host={endpoint.Property(EndpointProperty.Host)};Port={endpoint.Property(EndpointProperty.Port)};Database=wholesale;Username=wholesale_sales"
    )
);

// Startup verifies both logins and the Sales policies, so the API waits for the setup below.
var api = builder
    .AddDotnetProject("api", "../Api/Wholesale.Api.csproj", options =>
        options.ExcludeLaunchProfile = true
    )
    .WithReference(access, connectionName: "Access")
    .WithReference(sales, connectionName: "Sales")
    .WithEnvironment("RuntimePasswords__Access", accessPassword)
    .WithEnvironment("RuntimePasswords__Sales", salesPassword)
    .WithHttpEndpoint(name: "http")
    .WithHttpsEndpoint(name: "https")
    .WithHttpHealthCheck("/health/ready")
    .WaitFor(database);

// Finite command that runs once per AppHost start, before the API, and adds only what is missing.
// It is not a seed reconciliation worker.
var setup = builder
    .AddDotnetProject("demo-setup", "../Api/Wholesale.Api.csproj", options =>
        options.ExcludeLaunchProfile = true
    )
    .WithReference(database, connectionName: "Setup")
    .WithReference(access, connectionName: "Access")
    .WithReference(sales, connectionName: "Sales")
    .WithEnvironment("RuntimePasswords__Access", accessPassword)
    .WithEnvironment("RuntimePasswords__Sales", salesPassword)
    .WithArgs("--initialize-demo")
    .WaitFor(database);
api.WaitForCompletion(setup);

if (builder.Configuration.GetValue("LocalDevelopment:UseLocalIdentityProvider", false))
{
    var adminPassword = builder.AddParameter("keycloak-password", secret: true);
    var clientSecret = builder.AddParameter("oidc-client-secret", secret: true);
    var userPassword = builder.AddParameter("demo-user-password", secret: true);
    var keycloak = builder
        .AddKeycloak(
            "keycloak",
            builder.Configuration.GetValue("LocalDevelopment:KeycloakPort", 58081),
            adminPassword: adminPassword
        )
        .WithPinnedImage(
            "quay.io/keycloak/keycloak:26.8.0@sha256:27b3230fbabb8c9ff3c66c864cf09dcd8a41aca82e5100679d109ef0eeb05741"
        )
        .WithRealmImport("./Keycloak")
        .WithEnvironment("WHOLESALE_CLIENT_SECRET", clientSecret)
        .WithEnvironment("WHOLESALE_USER_PASSWORD", userPassword)
        .WithEnvironment(
            "WHOLESALE_CALLBACK",
            ReferenceExpression.Create(
                $"{api.GetEndpoint("https", KnownNetworkIdentifiers.LocalhostNetwork)}/signin-oidc"
            )
        )
        .WithEnvironment(
            "WHOLESALE_SIGNOUT_CALLBACK",
            ReferenceExpression.Create(
                $"{api.GetEndpoint("https", KnownNetworkIdentifiers.LocalhostNetwork)}/signout-callback-oidc"
            )
        );
    var issuer = ReferenceExpression.Create($"{keycloak.GetEndpoint("http")}/realms/wholesale");
    api.WithReference(keycloak)
        .WithEnvironment("Oidc__Authority", issuer)
        .WithEnvironment("Oidc__ClientId", "wholesale-bff")
        .WithEnvironment("Oidc__ClientSecret", clientSecret)
        .WaitFor(keycloak);
    setup
        .WithEnvironment("DemoIdentity__Issuer", issuer)
        .WithEnvironment("DemoIdentity__AlphaSubject", "20000000-0000-0000-0000-000000000001")
        .WithEnvironment("DemoIdentity__BetaSubject", "20000000-0000-0000-0000-000000000002")
        .WaitFor(keycloak);
}
else
{
    api.WithEnvironment("Oidc__Authority", builder.AddParameter("oidc-authority"))
        .WithEnvironment("Oidc__ClientId", builder.AddParameter("oidc-client-id"));
}

await builder.Build().RunAsync();
