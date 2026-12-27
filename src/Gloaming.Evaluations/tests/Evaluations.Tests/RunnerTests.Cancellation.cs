using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Gloaming.Evaluations.Tests;

// What the caller of a wrapped chat client receives when a token is cancelled. The client gets a
// token that the wrapper linked, so only the wrapper can tell which of the callers' tokens it
// stands for.
public sealed partial class RunnerTests
{
    private const string Response = "response";

    // Where the client of a streamed response can end: each is a step of the wrapper's enumeration.
    private static readonly string[] StreamSteps =
    [
        "call",
        "enumerator",
        "read",
        "current",
        "disposal at the end",
        "disposal after a break",
    ];

    public static TheoryData<string> Steps { get; } = new([Response, .. StreamSteps]);

    public static TheoryData<string, string> StepsAndFailures { get; } =
        new MatrixTheoryData<string, string>(
            [Response, .. StreamSteps],
            ["refusal", "database error", "another token"]
        );

    // The call's own token comes first, then the enumeration's, then the attempt's.
    public static TheoryData<string, string, string> StreamStepsAndTokens { get; } =
        new()
        {
            { "read", "call", "call" },
            { "read", "enumeration", "enumeration" },
            { "read", "attempt", "attempt" },
            { "read", "enumeration, call", "call" },
            { "read", "attempt, enumeration", "enumeration" },
            { "read", "attempt, enumeration, call", "call" },
            { "disposal after a break", "enumeration", "enumeration" },
            { "disposal after a break", "enumeration, call", "call" },
        };

    [Theory]
    [MemberData(nameof(Steps))]
    public async Task ModelCall_WhoseClientNamesTheLinkedToken_ThrowsTheCallersCancellation(
        string step
    )
    {
        using var caller = new CancellationTokenSource();
        var client = new SteppedClient(step, caller.Cancel, Cancelled);

        var thrown = await CallAsync(client, step, caller.Token, CancellationToken.None);

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(client.Thrown, cancelled.InnerException);
        Assert.NotEqual(caller.Token, client.Received);
    }

    [Theory]
    [MemberData(nameof(StreamStepsAndTokens))]
    public async Task StreamedCall_CancelledThroughSeveralTokens_NamesTheFirstInTheOrder(
        string step,
        string cancelledTokens,
        string expected
    )
    {
        using var call = new CancellationTokenSource();
        using var enumeration = new CancellationTokenSource();
        using var attempt = new CancellationTokenSource();
        var sources = new Dictionary<string, CancellationTokenSource>
        {
            ["call"] = call,
            ["enumeration"] = enumeration,
            ["attempt"] = attempt,
        };
        var client = new SteppedClient(
            step,
            () =>
            {
                foreach (string name in cancelledTokens.Split(", "))
                    sources[name].Cancel();
            },
            Cancelled
        );

        CancellationToken attemptToken = default;
        var thrown = await CallAsync(
            client,
            step,
            call.Token,
            enumeration.Token,
            attempt.Token,
            token => attemptToken = token
        );

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(
            expected == "attempt" ? attemptToken : sources[expected].Token,
            cancelled.CancellationToken
        );
        Assert.Same(client.Thrown, cancelled.InnerException);
    }

    // The wrapper made none of these: they are the client's own, whatever the token says by then.
    [Theory]
    [MemberData(nameof(StepsAndFailures))]
    public async Task ModelCall_WhoseClientFailsItsOwnWayAfterCancellation_ThrowsThatFailure(
        string step,
        string kind
    )
    {
        using var caller = new CancellationTokenSource();
        Exception failure = kind switch
        {
            "refusal" => new InvalidOperationException("refused by the consumer"),
            "database error" => new CancelledStatement(),
            _ => new OperationCanceledException(new CancellationToken(canceled: true)),
        };

        var thrown = await CallAsync(
            new SteppedClient(step, caller.Cancel, _ => failure),
            step,
            caller.Token,
            CancellationToken.None
        );

        Assert.Same(failure, thrown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRead_WhoseDisposalFailsToo_KeepsTheFailureOfTheRead(bool cancel)
    {
        using var caller = new CancellationTokenSource();
        var failure = new InvalidOperationException("refused by the consumer");
        var client = new SteppedClient(
            "read",
            cancel ? caller.Cancel : () => { },
            token => cancel ? Cancelled(token) : failure,
            new IOException("The connection is gone.")
        );

        var thrown = await CallAsync(client, "read", caller.Token, CancellationToken.None);

        if (!cancel)
        {
            Assert.Same(failure, thrown);
            return;
        }

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(client.Thrown, cancelled.InnerException);
    }

    // A client's own iterator, whose finally block runs because the caller stops reading.
    [Fact]
    public async Task BrokenOffStream_WhoseIteratorIsCancelledInItsFinallyBlock_ThrowsTheCallersCancellation()
    {
        using var caller = new CancellationTokenSource();
        using var client = new CleaningClient(caller);

        var thrown = await CallAsync(
            client,
            "disposal after a break",
            CancellationToken.None,
            caller.Token
        );

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Equal(
            client.Received,
            Assert
                .IsAssignableFrom<OperationCanceledException>(cancelled.InnerException)
                .CancellationToken
        );
    }

    [Theory]
    [InlineData("call", "call")]
    [InlineData("enumeration", "enumeration")]
    [InlineData("enumeration, call", "call")]
    public async Task StreamedCall_WithATokenCancelledBefore_ThrowsItWithoutReachingTheClient(
        string cancelledTokens,
        string expected
    )
    {
        using var call = new CancellationTokenSource();
        using var enumeration = new CancellationTokenSource();
        if (cancelledTokens.Contains("call", StringComparison.Ordinal))
            await call.CancelAsync();

        if (cancelledTokens.Contains("enumeration", StringComparison.Ordinal))
            await enumeration.CancelAsync();

        var calls = 0;
        Exception? thrown = null;
        var report = await RunAsync(async wrap =>
        {
            using var client = wrap(new CountingClient(() => calls++));
            thrown = await Record.ExceptionAsync(() =>
                ReadAsync(client, call.Token, enumeration.Token)
            );
        });

        Assert.Equal(
            expected == "call" ? call.Token : enumeration.Token,
            Assert.IsType<OperationCanceledException>(thrown).CancellationToken
        );
        Assert.Equal(0, calls);
        Assert.Equal(0, report.ModelCalls);
    }

    // A response that nobody reads is no call.
    [Fact]
    public async Task StreamedResponse_ReadTwiceAndOnceBrokenOff_SpendsOncePerEnumeration()
    {
        var calls = 0;
        var report = await RunAsync(async wrap =>
        {
            using var client = wrap(new CountingClient(() => calls++));
            var updates = client.GetStreamingResponseAsync([], cancellationToken: Token);
            await using (updates.GetAsyncEnumerator(Token)) { }

            await foreach (var _ in updates) { }

            await foreach (var _ in updates)
                break;
        });

        Assert.Equal(2, calls);
        Assert.Equal(2, report.ModelCalls);
    }

    // A call whose own token is not cancelled still ends when the run is cancelled, and spends
    // nothing.
    [Theory]
    [InlineData(Response)]
    [InlineData("read")]
    public async Task ModelCall_AfterOnlyTheRunWasCancelled_IsCancelledWithoutReachingTheClient(
        string step
    )
    {
        using var run = new CancellationTokenSource();
        var calls = 0;
        Exception? thrown = null;
        var report = await RunAsync(
            async wrap =>
            {
                using var client = wrap(new CountingClient(() => calls++));
                await run.CancelAsync();
                thrown = await Record.ExceptionAsync(() =>
                    step == Response
                        ? client.GetResponseAsync([], cancellationToken: Token)
                        : ReadAsync(client, Token, CancellationToken.None)
                );
            },
            run.Token
        );

        Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(0, calls);
        Assert.Equal(0, report.ModelCalls);
    }

    private static OperationCanceledException Cancelled(CancellationToken token) => new(token);

    // Runs one attempt whose target gets the wrapping method, with room for more calls than it
    // makes.
    private static Task<EvaluationReport<int>> RunAsync(
        Func<Func<IChatClient, IChatClient>, Task> target,
        CancellationToken? run = null,
        Action<CancellationToken>? attempt = null
    ) => EvaluationRunner.RunAsync(Suite(), [Target("model", async (input, execution, token) =>
                {
                    attempt?.Invoke(token);
                    await target(execution.WrapChatClient);
                    return input;
                })], new() { MaxModelCalls = 5 }, cancellationToken: run ?? Token);

    private static async Task<Exception?> CallAsync(
        IChatClient inner,
        string step,
        CancellationToken call,
        CancellationToken enumeration,
        CancellationToken? run = null,
        Action<CancellationToken>? attempt = null
    )
    {
        Exception? thrown = null;
        var report = await RunAsync(
            async wrap =>
            {
                using var client = wrap(inner);
                thrown = await Record.ExceptionAsync(() =>
                    step == Response
                        ? client.GetResponseAsync([], cancellationToken: call)
                        : ReadAsync(client, call, enumeration, step == "disposal after a break")
                );
            },
            run,
            attempt
        );

        Assert.Equal(1, report.ModelCalls);
        return thrown;
    }

    private static async Task ReadAsync(
        IChatClient client,
        CancellationToken call,
        CancellationToken enumeration,
        bool breaksOff = false
    )
    {
        await foreach (
            var _ in client
                .GetStreamingResponseAsync([], cancellationToken: call)
                .WithCancellation(enumeration)
        )
            if (breaksOff)
                break;
    }

    private sealed class CancelledStatement() : DbException("Operation cancelled by user.");

    // Answers with one update and fails in one step, after it cancelled what the test names.
    private sealed class SteppedClient(
        string failing,
        Action cancel,
        Func<CancellationToken, Exception> failure,
        Exception? disposal = null
    ) : IChatClient, IAsyncEnumerable<ChatResponseUpdate>, IAsyncEnumerator<ChatResponseUpdate>
    {
        private bool _read;

        public CancellationToken Received { get; private set; }

        public Exception? Thrown { get; private set; }

        public ChatResponseUpdate Current
        {
            get
            {
                FailIn("current");
                return new(ChatRole.Assistant, "fixture");
            }
        }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default
        )
        {
            Received = cancellationToken;
            await Task.Yield();
            FailIn(Response);
            return new();
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default
        )
        {
            Received = cancellationToken;
            FailIn("call");
            return this;
        }

        public IAsyncEnumerator<ChatResponseUpdate> GetAsyncEnumerator(
            CancellationToken cancellationToken = default
        )
        {
            FailIn("enumerator");
            return this;
        }

        public async ValueTask<bool> MoveNextAsync()
        {
            await Task.Yield();
            FailIn("read");
            return _read = !_read;
        }

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            if (disposal is not null)
                throw disposal;

            FailIn(_read ? "disposal after a break" : "disposal at the end");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }

        private void FailIn(string step)
        {
            if (step != failing)
                return;

            cancel();
            throw Thrown = failure(Received);
        }
    }

    private sealed class CleaningClient(CancellationTokenSource caller) : IChatClient
    {
        public CancellationToken Received { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            Received = cancellationToken;
            try
            {
                yield return new(ChatRole.Assistant, "fixture");
            }
            finally
            {
                await caller.CancelAsync();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
