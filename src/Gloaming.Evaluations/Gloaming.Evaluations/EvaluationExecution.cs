using System.Collections.Concurrent;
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
    /// is already cancelled, in both cases without calling <paramref name="client"/>. A streamed
    /// response is one call for each time that it is enumerated, and it is also cancelled by the
    /// token of the enumeration.
    /// </para>
    /// <para>
    /// A cancellation that arrives while the call runs reaches <paramref name="client"/> through a
    /// token that the wrapper links from these tokens. When <paramref name="client"/> ends with an
    /// <see cref="OperationCanceledException"/> that names the linked token, the wrapper throws one
    /// with the token that was cancelled instead, and with the client's inside. When several were,
    /// it names the call's first, then the enumeration's, then the attempt's. Every other exception
    /// of <paramref name="client"/> gets out as it is, and a response that completes is returned.
    /// The call stays counted and can have reached the model.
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
            using var cancellation = new CallCancellation(
                cancellationToken,
                execution._cancellationToken
            );
            cancellation.ThrowIfRequested();

            execution.Spend();
            return await cancellation.RunAsync(() =>
                base.GetResponseAsync(messages, options, cancellation.Token)
            );
        }

        // Not an iterator with [EnumeratorCancellation]: the compiler would combine this token with
        // the enumeration's into one that the caller doesn't have.
        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default
        ) =>
            new Updates(enumeration =>
                ReadAsync(messages, options, cancellationToken, enumeration)
            );

        // Each enumeration is a call of its own: it spends once, when its first update is read.
        private async IAsyncEnumerator<ChatResponseUpdate> ReadAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options,
            CancellationToken call,
            CancellationToken enumeration
        )
        {
            using var cancellation = new CallCancellation(
                call,
                enumeration,
                execution._cancellationToken
            );
            cancellation.ThrowIfRequested();

            execution.Spend();
            var updates = await cancellation.RunAsync(() =>
                Task.FromResult(
                    base.GetStreamingResponseAsync(messages, options, cancellation.Token)
                        .GetAsyncEnumerator(CancellationToken.None)
                )
            );
            ChatResponseUpdate? update = null;
            bool failed = false;
            try
            {
                while (await MoveNextAsync())
                    yield return update!;
            }
            finally
            {
                await DisposeAsync();
            }

            async Task<bool> MoveNextAsync()
            {
                try
                {
                    return await cancellation.RunAsync(async () =>
                    {
                        if (!await updates.MoveNextAsync())
                            return false;

                        update = updates.Current;
                        return true;
                    });
                }
                catch
                {
                    failed = true;
                    throw;
                }
            }

            async Task DisposeAsync()
            {
                try
                {
                    await cancellation.RunAsync(async () =>
                    {
                        await updates.DisposeAsync();
                        return true;
                    });
                }
                catch when (failed)
                {
                    // Keep the failure of the read primary if disposing the stream also fails.
                }
            }
        }
    }

    private sealed class Updates(Func<CancellationToken, IAsyncEnumerator<ChatResponseUpdate>> read)
        : IAsyncEnumerable<ChatResponseUpdate>
    {
        public IAsyncEnumerator<ChatResponseUpdate> GetAsyncEnumerator(
            CancellationToken cancellationToken = default
        ) => read(cancellationToken);
    }

    // The client gets a token that links the callers' tokens, and nobody else has that one. A
    // cancellation that names it is reported with the first of the callers' tokens that is
    // cancelled. Whatever else the client throws is its own.
    private sealed class CallCancellation(params CancellationToken[] callers) : IDisposable
    {
        private readonly CancellationTokenSource _linked =
            CancellationTokenSource.CreateLinkedTokenSource(callers);

        internal CancellationToken Token => _linked.Token;

        public void Dispose() => _linked.Dispose();

        internal void ThrowIfRequested()
        {
            foreach (var caller in callers)
                caller.ThrowIfCancellationRequested();
        }

        internal async Task<T> RunAsync<T>(Func<Task<T>> call)
        {
            try
            {
                return await call();
            }
            catch (OperationCanceledException cancelled)
                when (_linked.IsCancellationRequested && cancelled.CancellationToken == Token)
            {
                throw new OperationCanceledException(
                    "The caller cancelled the operation.",
                    cancelled,
                    callers.First(caller => caller.IsCancellationRequested)
                );
            }
        }
    }
}
