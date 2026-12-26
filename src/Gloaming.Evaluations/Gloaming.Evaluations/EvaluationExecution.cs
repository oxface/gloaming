using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Gloaming.Evaluations;

/// <summary>
/// The state of one attempt: its recorded evidence and its access to the run's budget of chat
/// calls.
/// </summary>
public sealed class EvaluationExecution
{
    private readonly EvaluationCallBudget _budget;
    private readonly CancellationToken _cancellationToken;
    private readonly ConcurrentDictionary<string, JsonElement> _artifacts = new(
        StringComparer.Ordinal
    );
    private int _modelCalls;
    private int _limitReached;

    internal EvaluationExecution(EvaluationCallBudget budget, CancellationToken cancellationToken)
    {
        _budget = budget;
        _cancellationToken = cancellationToken;
    }

    /// <summary>
    /// The number of wrapped chat calls the budget allowed this attempt, including its judges.
    /// </summary>
    public int ModelCalls => Volatile.Read(ref _modelCalls);

    internal bool LimitReached => Volatile.Read(ref _limitReached) != 0;
    internal IReadOnlyDictionary<string, JsonElement> Artifacts =>
        new Dictionary<string, JsonElement>(_artifacts);

    /// <summary>Records a named piece of JSON evidence for the report.</summary>
    /// <remarks>The value is copied.</remarks>
    /// <param name="name">The evidence's name, unique within the attempt.</param>
    /// <param name="value">The evidence.</param>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is blank or already used in this
    /// attempt, or <paramref name="value"/> is undefined.</exception>
    public void RecordArtifact(string name, JsonElement value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (value.ValueKind == JsonValueKind.Undefined)
            throw new ArgumentException("Defined JSON evidence is required.", nameof(value));

        if (!_artifacts.TryAdd(name, value.Clone()))
            throw new ArgumentException(
                "Artifact names must be unique within an attempt.",
                nameof(name)
            );
    }

    /// <summary>
    /// Wraps a chat client so that each of its calls spends from the run's budget.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Wrap the client that reaches the model, below tool loops and retries, so that every call is
    /// counted. Disposing the wrapper disposes <paramref name="client"/>.
    /// </para>
    /// <para>
    /// A call of the wrapper throws <see cref="EvaluationCallLimitException"/> when the budget is
    /// spent, and <see cref="OperationCanceledException"/> when the call's token or the attempt's
    /// is already cancelled, in both cases without calling <paramref name="client"/>. A
    /// cancellation that arrives while the call runs reaches <paramref name="client"/> through its
    /// token, and the call stays counted.
    /// </para>
    /// </remarks>
    /// <param name="client">The chat client to wrap.</param>
    /// <returns>The wrapping chat client.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> is null.</exception>
    public IChatClient WrapChatClient(IChatClient client)
    {
        ArgumentNullException.ThrowIfNull(client);

        return new BudgetClient(client, this);
    }

    private void Spend()
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (!_budget.TrySpend())
        {
            Interlocked.Exchange(ref _limitReached, 1);
            throw new EvaluationCallLimitException();
        }

        Interlocked.Increment(ref _modelCalls);
    }

    private sealed class BudgetClient(IChatClient inner, EvaluationExecution execution)
        : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default
        )
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                execution._cancellationToken
            );
            linked.Token.ThrowIfCancellationRequested();
            execution.Spend();
            return await base.GetResponseAsync(messages, options, linked.Token);
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                execution._cancellationToken
            );
            linked.Token.ThrowIfCancellationRequested();
            execution.Spend();
            await foreach (
                var update in base.GetStreamingResponseAsync(messages, options, linked.Token)
            )
                yield return update;
        }
    }
}
