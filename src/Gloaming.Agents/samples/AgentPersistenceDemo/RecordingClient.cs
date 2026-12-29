using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Gloaming.Samples.AgentPersistenceDemo;

public sealed class RecordingClient : IChatClient
{
    public List<string> Inputs { get; } = [];
    public Func<CancellationToken, Task>? BeforeResponse { get; set; }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        if (BeforeResponse is not null)
            await BeforeResponse(cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();

        var values = messages.ToArray();
        Inputs.Add(string.Join("\n", values.Select(x => x.Text)));
        return new(new ChatMessage(ChatRole.Assistant, "Draft: " + values.Last().Text))
        {
            FinishReason = ChatFinishReason.Stop,
        };
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        foreach (
            var update in (
                await GetResponseAsync(messages, options, cancellationToken)
            ).ToChatResponseUpdates()
        )
            yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() { }
}
