using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Tests;

// Answers with the last message and records the messages of each call.
internal sealed class ScriptedClient : IChatClient
{
    public List<string> Inputs { get; } = [];

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var values = messages.ToArray();
        Inputs.Add(string.Join("\n", values.Select(x => x.Text)));
        return Task.FromResult(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "Draft: " + values.Last().Text))
            {
                FinishReason = ChatFinishReason.Stop,
            }
        );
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
