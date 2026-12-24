using Aspire.Hosting.ApplicationModel;

namespace Gloaming.Samples.Wholesale.Orchestration.Logto;

internal static class LogtoExtensions
{
    // The Community Toolkit's resource serves plain HTTP and sets no ENDPOINT. The API takes only an
    // HTTPS issuer, and Logto derives its issuers from ENDPOINT and ADMIN_ENDPOINT, so they are the
    // addresses the browser uses.
    public static IResourceBuilder<LogtoResource> WithLocalHttps(
        this IResourceBuilder<LogtoResource> logto
    ) =>
#pragma warning disable ASPIRECERTIFICATES001 // No stable API gives a container the certificate.
        logto
            .WithEndpoint("http", endpoint => endpoint.UriScheme = "https")
            .WithEndpoint("admin", endpoint => endpoint.UriScheme = "https")
            .WithHttpsDeveloperCertificate()
            .WithHttpsCertificateConfiguration(context =>
            {
                context.EnvironmentVariables["HTTPS_CERT_PATH"] = context.CertificatePath;
                context.EnvironmentVariables["HTTPS_KEY_PATH"] = context.KeyPath;
                return Task.CompletedTask;
            })
            .WithEnvironment("ENDPOINT", HostUrl(logto, "http"))
            .WithEnvironment("ADMIN_ENDPOINT", HostUrl(logto, "admin"));
#pragma warning restore ASPIRECERTIFICATES001

    // An endpoint's address on this machine, for the browser and the AppHost's processes.
    public static ReferenceExpression HostUrl<T>(IResourceBuilder<T> resource, string endpoint)
        where T : IResourceWithEndpoints =>
        ReferenceExpression.Create(
            $"{resource.GetEndpoint(endpoint, KnownNetworkIdentifiers.LocalhostNetwork)}"
        );

    public static IResourceBuilder<LogtoProvisioningResource> AddLogtoProvisioning(
        this IDistributedApplicationBuilder builder,
        string name,
        IResourceBuilder<LogtoResource> logto,
        IResourceBuilder<PostgresDatabaseResource> database,
        ReferenceExpression application,
        IResourceBuilder<ParameterResource> userPassword
    ) =>
        builder
            .AddResource(new LogtoProvisioningResource(name))
            .WithInitialState(
                new CustomResourceSnapshot
                {
                    ResourceType = "LogtoProvisioning",
                    Properties = [],
                    State = KnownResourceStates.Waiting,
                }
            )
            .WaitFor(logto)
            .OnInitializeResource(
                async (resource, initialize, cancellation) =>
                {
                    int exitCode = 1;
                    try
                    {
                        // Waits for Logto: a custom resource honors WaitFor through this event.
                        await initialize.Eventing.PublishAsync(
                            new BeforeResourceStartedEvent(resource, initialize.Services),
                            cancellation
                        );
                        await initialize.Notifications.PublishUpdateAsync(resource, snapshot =>
                            snapshot with
                            {
                                State = KnownResourceStates.Running,
                                StartTimeStamp = DateTime.UtcNow,
                            }
                        );
                        using var provisioner = new LogtoProvisioner(
                            await RequireAsync(HostUrl(logto, "http"), cancellation),
                            await RequireAsync(HostUrl(logto, "admin"), cancellation),
                            initialize.Logger
                        );
                        await provisioner.SignInAsync(
                            await RequireAsync(
                                database.Resource.ConnectionStringExpression,
                                cancellation
                            ),
                            cancellation
                        );
                        resource.Complete(
                            await provisioner.ProvisionAsync(
                                await RequireAsync(application, cancellation),
                                await RequireAsync(userPassword.Resource, cancellation),
                                cancellation
                            )
                        );
                        exitCode = 0;
                    }
                    catch (Exception error) when (!cancellation.IsCancellationRequested)
                    {
                        LogtoProvisioner.LogFailure(initialize.Logger, error);
                    }

                    await initialize.Notifications.PublishUpdateAsync(resource, snapshot =>
                        snapshot with
                        {
                            State = KnownResourceStates.Finished,
                            ExitCode = exitCode,
                            StopTimeStamp = DateTime.UtcNow,
                        }
                    );
                }
            );

    private static async Task<string> RequireAsync(
        IValueProvider value,
        CancellationToken cancellation
    ) =>
        await value.GetValueAsync(cancellation)
        ?? throw new InvalidOperationException("Logto provisioning lacks an input value.");
}
