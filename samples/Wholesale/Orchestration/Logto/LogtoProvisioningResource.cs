using Aspire.Hosting.ApplicationModel;

namespace Gloaming.Samples.Wholesale.Orchestration.Logto;

// A finite resource that runs inside the AppHost. Its output is the client that Logto generated.
internal sealed class LogtoProvisioningResource(string name)
    : Resource(name),
        IResourceWithWaitSupport
{
    private readonly TaskCompletionSource<LogtoClient> _client = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    public Task<LogtoClient> Client => _client.Task;

    public void Complete(LogtoClient client) => _client.TrySetResult(client);
}
