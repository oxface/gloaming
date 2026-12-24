using Aspire.Hosting.ApplicationModel;
using Gloaming.Samples.Wholesale.AppHost;
using Gloaming.Samples.Wholesale.AppHost.Logto;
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

// The API runs only on three restricted logins. Their passwords are separate secret parameters;
// the API escapes them with Npgsql's builder. Only the finite setup holds the owner credential.
var accessPassword = builder.AddParameter("access-runtime-password", secret: true);
var salesPassword = builder.AddParameter("sales-runtime-password", secret: true);
var inventoryPassword = builder.AddParameter("inventory-runtime-password", secret: true);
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
var inventory = builder.AddConnectionString(
    "inventory-runtime",
    ReferenceExpression.Create(
        $"Host={endpoint.Property(EndpointProperty.Host)};Port={endpoint.Property(EndpointProperty.Port)};Database=wholesale;Username=wholesale_inventory"
    )
);

// Startup verifies the logins and the Sales policies, so the API waits for the setup below.
var api = builder
    .AddDotnetProject("api", "../Api/Wholesale.Api.csproj", options =>
        options.ExcludeLaunchProfile = true
    )
    .WithReference(access, connectionName: "Access")
    .WithReference(sales, connectionName: "Sales")
    .WithReference(inventory, connectionName: "Inventory")
    .WithEnvironment("RuntimePasswords__Access", accessPassword)
    .WithEnvironment("RuntimePasswords__Sales", salesPassword)
    .WithEnvironment("RuntimePasswords__Inventory", inventoryPassword)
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
    .WithReference(inventory, connectionName: "Inventory")
    .WithEnvironment("RuntimePasswords__Access", accessPassword)
    .WithEnvironment("RuntimePasswords__Sales", salesPassword)
    .WithEnvironment("RuntimePasswords__Inventory", inventoryPassword)
    .WithArgs("--initialize-demo")
    .WaitFor(database);
api.WaitForCompletion(setup);

var userPassword = builder.AddParameter("demo-user-password", secret: true);
var logtoDatabase = postgres.AddDatabase("logto-db", "logto");
var logto = builder
    .AddLogto(
        "logto",
        postgres,
        logtoDatabase.Resource.DatabaseName,
        port: builder.Configuration.GetValue("LocalDevelopment:LogtoPort", 58081)
    )
    .WithPinnedImage(
        "svhd/logto:1.47.0@sha256:178f43826ac7fca253e1bb730ad6b18a969bec17894fd462ad655f8de4cd8bbf"
    )
    .WithDatabaseSeeding()
    .WithLocalHttps()
    // The resource checks its main server; the admin one starts last.
    .WithHttpHealthCheck("/api/status", 204, "admin")
    .WaitFor(logtoDatabase);
var provisioning = builder.AddLogtoProvisioning(
    "logto-provisioning",
    logto,
    logtoDatabase,
    LogtoExtensions.HostUrl(api, "https"),
    userPassword
);
var issuer = ReferenceExpression.Create($"{LogtoExtensions.HostUrl(logto, "http")}/oidc");
api.WithEnvironment("Oidc__Authority", issuer)
    .WithEnvironment(async context =>
    {
        var client = await provisioning.Resource.Client.WaitAsync(context.CancellationToken);
        context.EnvironmentVariables["Oidc__ClientId"] = client.Id;
        // Aspire redacts a value only when it comes from a secret parameter.
        context.EnvironmentVariables["Oidc__ClientSecret"] = new ParameterResource(
            "oidc-client-secret",
            _ => client.Secret,
            secret: true
        );
    })
    // Logto puts "email" and "roles" in the ID token only when they are requested.
    .WithEnvironment("Authentication__Schemes__oidc__Scope__0", "openid")
    .WithEnvironment("Authentication__Schemes__oidc__Scope__1", "profile")
    .WithEnvironment("Authentication__Schemes__oidc__Scope__2", "email")
    .WithEnvironment("Authentication__Schemes__oidc__Scope__3", "roles")
    .WaitForCompletion(provisioning);
setup
    .WithEnvironment("DemoIdentity__Issuer", issuer)
    .WithEnvironment("DemoIdentity__AlphaSubject", LogtoProvisioner.AlphaId)
    .WithEnvironment("DemoIdentity__BetaSubject", LogtoProvisioner.BetaId);

// Nothing here can be published: provisioning needs a running Logto.
builder.OnBeforePublish(
    (_, _) =>
        throw new InvalidOperationException(
            "This AppHost is for local runs only. A deployment needs an AppHost of its own."
        )
);

await builder.Build().RunAsync();
