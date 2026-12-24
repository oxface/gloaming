using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using Gloaming.Samples.Wholesale.Orchestration.Logto;

namespace Gloaming.Samples.Wholesale.Orchestration;

// Each `Add` method adds one resource of the sample, with the parameter it needs. What differs
// between the AppHosts, such as the data volume, is not here: an AppHost adds it itself.
internal static class WholesaleResourceExtensions
{
    // Relative to the AppHost's folder; each AppHost of the sample is a sibling of the Api.
    private const string ApiProject = "../Api/Wholesale.Api.csproj";

    public static IResourceBuilder<PostgresServerResource> AddWholesalePostgres(
        this IDistributedApplicationBuilder builder,
        string name
    ) =>
        builder
            .AddPostgres(name, password: builder.AddParameter($"{name}-password", secret: true))
            .WithPinnedImage(
                "postgres:18.6@sha256:e3d24f6906d0760bf4da0dae872415391ededefad23fd471c47dc53b0ddf3c42"
            );

    public static RuntimeConnection AddRuntimeConnection(
        this IDistributedApplicationBuilder builder,
        string name,
        IResourceBuilder<PostgresDatabaseResource> database,
        string username
    )
    {
        var password = builder.AddParameter($"{name}-password", secret: true);
        var endpoint = database.Resource.Parent.PrimaryEndpoint;
        var connectionString = builder.AddConnectionString(
            name,
            ReferenceExpression.Create(
                $"Host={endpoint.Property(EndpointProperty.Host)};Port={endpoint.Property(EndpointProperty.Port)};Database={database.Resource.DatabaseName};Username={username}"
            )
        );
        return new RuntimeConnection(connectionString, password);
    }

    public static IResourceBuilder<LogtoResource> AddWholesaleLogto(
        this IDistributedApplicationBuilder builder,
        string name,
        IResourceBuilder<PostgresServerResource> postgres,
        IResourceBuilder<PostgresDatabaseResource> database,
        int? port
    ) =>
        builder
            .AddLogto(name, postgres, database.Resource.DatabaseName, port: port)
            .WithPinnedImage(
                "svhd/logto:1.47.0@sha256:178f43826ac7fca253e1bb730ad6b18a969bec17894fd462ad655f8de4cd8bbf"
            )
            .WithDatabaseSeeding()
            .WithLocalHttps()
            // The resource checks its main server; the admin one starts last.
            .WithHttpHealthCheck("/api/status", 204, "admin")
            .WaitFor(database);

    // Finite command that runs once per AppHost start, before the API, and adds only what is
    // missing. It is not a seed reconciliation worker. Only it holds the owner credential.
    public static IResourceBuilder<DotnetProjectResource> AddDemoSetup(
        this IDistributedApplicationBuilder builder,
        string name,
        IResourceBuilder<PostgresDatabaseResource> database,
        RuntimeConnection access,
        RuntimeConnection sales,
        RuntimeConnection inventory,
        IResourceBuilder<LogtoResource> logto
    ) =>
        builder
            .AddDotnetProject(name, ApiProject, options => options.ExcludeLaunchProfile = true)
            .WithReference(database, connectionName: "Setup")
            .WithRuntimeConnection("Access", access)
            .WithRuntimeConnection("Sales", sales)
            .WithRuntimeConnection("Inventory", inventory)
            .WithEnvironment("DemoIdentity__Issuer", Issuer(logto))
            .WithEnvironment("DemoIdentity__AlphaSubject", LogtoProvisioner.AlphaId)
            .WithEnvironment("DemoIdentity__BetaSubject", LogtoProvisioner.BetaId)
            .WithArgs("--initialize-demo")
            .WaitFor(database);

    // Startup verifies the logins and the Sales policies, so the API waits for the setup.
    public static IResourceBuilder<DotnetProjectResource> AddWholesaleApi(
        this IDistributedApplicationBuilder builder,
        string name,
        IResourceBuilder<PostgresDatabaseResource> database,
        RuntimeConnection access,
        RuntimeConnection sales,
        RuntimeConnection inventory,
        IResourceBuilder<DotnetProjectResource> setup
    ) =>
        builder
            .AddDotnetProject(name, ApiProject, options => options.ExcludeLaunchProfile = true)
            .WithRuntimeConnection("Access", access)
            .WithRuntimeConnection("Sales", sales)
            .WithRuntimeConnection("Inventory", inventory)
            .WithHttpEndpoint(name: "http")
            .WithHttpsEndpoint(name: "https")
            .WithHttpHealthCheck("/health/ready")
            .WaitFor(database)
            .WaitForCompletion(setup);

    // Separate from AddWholesaleApi, because the provisioning needs the API's address first.
    public static IResourceBuilder<DotnetProjectResource> WithLogtoSignIn(
        this IResourceBuilder<DotnetProjectResource> api,
        IResourceBuilder<LogtoResource> logto,
        IResourceBuilder<LogtoProvisioningResource> provisioning
    ) =>
        api.WithEnvironment("Oidc__Authority", Issuer(logto))
            .WithEnvironment(async context =>
            {
                var client = await provisioning.Resource.Client.WaitAsync(
                    context.CancellationToken
                );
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

    // The API escapes the password with Npgsql's builder.
    private static IResourceBuilder<DotnetProjectResource> WithRuntimeConnection(
        this IResourceBuilder<DotnetProjectResource> project,
        string connectionName,
        RuntimeConnection connection
    ) =>
        project
            .WithReference(connection.ConnectionString, connectionName: connectionName)
            .WithEnvironment($"RuntimePasswords__{connectionName}", connection.Password);

    private static ReferenceExpression Issuer(IResourceBuilder<LogtoResource> logto) =>
        ReferenceExpression.Create($"{LogtoExtensions.HostUrl(logto, "http")}/oidc");
}
