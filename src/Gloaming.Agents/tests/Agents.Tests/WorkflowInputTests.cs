using System.Text.Json;
using Gloaming.Agents.TestSupport;
using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace Gloaming.Agents.Tests;

public sealed class WorkflowInputTests
{
    public static TheoryData<string> Starts => ["checkpoint-free", "start"];

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Input_OfATypeTheWorkflowDoesNotAccept_IsRefusedBeforeAHandlerRuns(
        string start
    )
    {
        var handled = new Counter();
        var executor = new HandlingExecutor<string>(handled);
        var observed = new RecordedEvents();

        var refusal = await Assert.ThrowsAsync<ArgumentException>(() =>
            Start(start, executor, 1, observed)
        );

        Assert.Equal("input", refusal.ParamName);
        Assert.Contains(typeof(int).ToString(), refusal.Message, StringComparison.Ordinal);
        Assert.Contains(executor.Id, refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, handled.Value);
        Assert.Empty(observed.Events);
    }

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Input_OfAnAcceptedTypeDeclaredAsObject_IsRefused(string start)
    {
        var handled = new Counter();
        var executor = new HandlingExecutor<string>(handled);

        await Assert.ThrowsAsync<ArgumentException>(() => Start<object>(start, executor, "input"));

        Assert.Equal(0, handled.Value);
    }

    [Fact]
    public async Task Checkpoint_OfARefusedInput_IsNotSaved()
    {
        var store = new CountingStore();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            NativeWorkflowExecution.StartAsync(
                new WorkflowBuilder(new HandlingExecutor<string>(new Counter())).Build(),
                1,
                store,
                cancellationToken: TestContext.Current.CancellationToken
            )
        );

        Assert.Equal(0, store.Created);
    }

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Input_OfATypeDerivedFromAnAcceptedOne_StartsTheWorkflow(string start)
    {
        var handled = new Counter();
        var executor = new HandlingExecutor<Request>(handled);

        await Start(start, executor, new UrgentRequest());

        Assert.Equal(1, handled.Value);
    }

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Input_ForAWorkflowThatAcceptsEveryType_StartsTheWorkflow(string start)
    {
        var handled = new Counter();
        var executor = new CatchAllExecutor(handled);

        await Start(start, executor, 1);

        Assert.Equal(1, handled.Value);
    }

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Input_ThatTheStartRequestPortTakes_RaisesTheRequest(string start)
    {
        Assert.Single(Requests(await Start(start, PortGraph(), new Request())));
        Assert.Single(Requests(await Start(start, PortGraph(), new UrgentRequest())));
        // The port goes by the runtime type, and takes a request of another port.
        Assert.Single(Requests(await Start<object>(start, PortGraph(), new Request())));
        Assert.Single(Requests(await Start(start, PortGraph(), new PortableValue(new Request()))));
        Assert.Single(Requests(await Start(start, PortGraph(), ForwardedRequest())));
    }

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Input_ThatTheStartRequestPortDoesNotTake_IsRefusedBeforeTheWorkflowStarts(
        string start
    )
    {
        var store = new MemoryCheckpointStore();
        var observed = new RecordedEvents();

        var refusal = await Assert.ThrowsAsync<ArgumentException>(() =>
            Start(start, PortGraph(), 1, observed, store)
        );

        Assert.Equal("input", refusal.ParamName);
        Assert.Contains(typeof(int).ToString(), refusal.Message, StringComparison.Ordinal);
        Assert.Contains("port", refusal.Message, StringComparison.Ordinal);
        Assert.Empty(observed.Events);
        Assert.Equal(0, store.Writes);
    }

    public static TheoryData<string, string> SubWorkflowStarts =>
        new MatrixTheoryData<string, string>(
            ["checkpoint-free", "start"],
            ["executor", "function", "port"]
        );

    [Theory]
    [MemberData(nameof(SubWorkflowStarts))]
    public async Task Input_ThatTheStartOfASubWorkflowTakes_ReachesIt(string start, string inner)
    {
        Assert.Equal(1, await Handled(new Request()));
        Assert.Equal(1, await Handled(new UrgentRequest()));
        // A sub-workflow goes by the runtime type.
        Assert.Equal(1, await Handled<object>(new Request()));
        Assert.Equal(1, await Handled(new PortableValue(new Request())));

        async Task<int> Handled<TInput>(TInput input)
            where TInput : notnull
        {
            var handled = new Counter();
            var events = await Start(start, Outer(Inner(inner, handled)), input);
            return handled.Value + Requests(events).Count();
        }
    }

    [Theory]
    [MemberData(nameof(SubWorkflowStarts))]
    public async Task Input_ThatTheStartOfASubWorkflowDoesNotTake_IsRefusedBeforeTheWorkflowStarts(
        string start,
        string inner
    )
    {
        var store = new MemoryCheckpointStore();
        var observed = new RecordedEvents();
        var handled = new Counter();

        var refusal = await Assert.ThrowsAsync<ArgumentException>(() =>
            Start(start, Outer(Inner(inner, handled)), 1, observed, store)
        );

        Assert.Equal("input", refusal.ParamName);
        Assert.Contains(typeof(int).ToString(), refusal.Message, StringComparison.Ordinal);
        Assert.Contains("sub", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, handled.Value);
        Assert.Empty(observed.Events);
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task Input_ForASubWorkflowThatStartsWithAnAgent_IsRefusedUnlessTheAgentTakesIt()
    {
        var events = await Start("start", Agent(), "input");

        // The sub-workflow and the agent in it.
        Assert.Equal(2, events.OfType<ExecutorCompletedEvent>().Count());
        await Assert.ThrowsAsync<ArgumentException>(() => Start("start", Agent(), 1));

        static Workflow Agent() => Outer(Graph(new ChatClientAgent(new ScriptedClient())));
    }

    [Fact]
    public async Task Input_ForASubWorkflowWhosePortTakesNoForwardedRequest_IsRefusedForOne()
    {
        Assert.Single(
            Requests(await Start("start", Outer(Graph(Port(wrapped: true))), ForwardedRequest()))
        );

        await Assert.ThrowsAsync<ArgumentException>(() =>
            Start("start", Outer(Graph(Port(wrapped: false))), ForwardedRequest())
        );
        // The factory of a copy keeps what the original allowed.
        var copy = new RequestPortBinding(RequestPort.Create<Request, string>("port")) with
        {
            AllowWrapped = false,
        };
        Assert.Single(Requests(await Start("start", Outer(Graph(copy)), ForwardedRequest())));
    }

    // The value that MAF replays is read from JSON when it is first asked for a type, and keeps what
    // that gave.
    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Input_ThatMafReplayedFromACheckpoint_ReachesTheWorkflowUnread(string start)
    {
        var seen = new List<object?>();
        var reader = new CatchAllExecutor(new Counter(), x => seen.Add(x.As<object>()));
        var readByAnExecutor = await ReplayedAsync();

        await Start(start, Graph(reader), readByAnExecutor);

        Assert.IsType<JsonElement>(Assert.Single(seen));
        Assert.Single(Requests(await Start(start, PortGraph(), await ReplayedAsync())));
    }

    public static TheoryData<string> ChangedBindings =>
        [
            "copied port with another port",
            "derived port with a factory",
            "sub-workflow with a copied executor that names another instance",
            "sub-workflow with a derived port that has a factory",
            "copied sub-workflow with another workflow",
            "sub-workflow with a copied executor that has a factory",
        ];

    // The factory of a copied or derived binding makes another executor than its properties tell.
    [Theory]
    [MemberData(nameof(ChangedBindings))]
    public async Task Input_ThatTheExecutorOfAChangedBindingTakes_IsHandled(string changed)
    {
        var handled = new Counter();
        var port = RequestPort.Create<Request, string>("handling");
        var wrongPort = RequestPort.Create<int, string>("handling");
        var right = new HandlingExecutor<Request>(handled);
        var wrong = new HandlingExecutor<int>(new Counter());
        Workflow graph;
        switch (changed)
        {
            case "copied port with another port":
                graph = Graph(new RequestPortBinding(port) with { Port = wrongPort });
                break;
            case "derived port with a factory":
                graph = Graph(new PortWithAFactory(wrongPort, right));
                break;
            case "sub-workflow with a copied executor that names another instance":
                graph = Outer(
                    Graph(new ExecutorInstanceBinding(right) with { ExecutorInstance = wrong })
                );
                break;
            case "sub-workflow with a derived port that has a factory":
                graph = Outer(Graph(new PortWithAFactory(wrongPort, right)));
                break;
            case "copied sub-workflow with another workflow":
                graph = Graph(
                    new SubworkflowBinding(Graph(right), "sub") with
                    {
                        WorkflowInstance = Graph(wrong),
                    }
                );
                break;
            default:
                graph = Outer(
                    Graph(
                        new ExecutorInstanceBinding(wrong) with
                        {
                            FactoryAsync = _ => ValueTask.FromResult<Executor>(right),
                        }
                    )
                );
                break;
        }

        var events = await Start("start", graph, new Request());

        Assert.Equal(1, handled.Value + Requests(events).Count());
    }

    // A copy can hold a factory of the application beside or behind MAF's own factory method.
    [Theory]
    [InlineData("port with two factories")]
    [InlineData("function with a factory")]
    public async Task Factories_InACopiedBinding_RunAsOftenAsInMaf(string copied)
    {
        var native = new Counter();
        await using (
            var run = await InProcessExecution.RunStreamingAsync(
                Copy(native, new Counter()),
                new Request(),
                CheckpointManager.CreateJson(new MemoryCheckpointStore()),
                cancellationToken: Token
            )
        )
        {
            await foreach (var _ in run.WatchStreamAsync(false, Token)) { }
        }

        var started = new Counter();
        var handled = new Counter();
        var events = await Start("start", Copy(started, handled), new Request());

        Assert.NotEqual(0, native.Value);
        Assert.Equal(native.Value, started.Value);
        Assert.Equal(1, handled.Value + Requests(events).Count());

        Workflow Copy(Counter created, Counter handled) => CopyOf(copied, created, handled);
    }

    // MAF reads the types after it initialized the executor, which can have added some.
    [Fact]
    public async Task Input_ThatAnExecutorNamesWhenItIsInitialized_ReachesItInASubWorkflow()
    {
        var handled = new Counter();

        await Start("start", Outer(Graph(new LateNamingExecutor(handled))), new Request());

        Assert.Equal(1, handled.Value);
    }

    // Naming a type later gives no handler for it.
    [Fact]
    public async Task Input_ThatAnInitializedExecutorCannotHandle_IsRefusedInASubWorkflow() =>
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Start("start", Outer(Graph(new InitializedExecutor())), 1)
        );

    // The factory of the copy hosts the first agent, so nothing may read the second one.
    [Fact]
    public async Task Agent_InACopiedBindingThatHostsAnother_IsNotReadByTheCheck()
    {
        var copy = new AIAgentBinding(
            new ChatClientAgent(new ScriptedClient()),
            emitEvents: false
        ) with
        {
            Agent = new UnreadableAgent(),
        };

        var events = await Start("start", Outer(Graph(copy)), "input");

        Assert.Equal(2, events.OfType<ExecutorCompletedEvent>().Count());
        await Assert.ThrowsAsync<ArgumentException>(() => Start("start", Outer(Graph(copy)), 1));
    }

    // MAF passes an int on to a start that names int?, and the run in it then finds no handler.
    [Theory]
    [InlineData("executor")]
    [InlineData("function")]
    public async Task Input_ForANullableTypeThatASubWorkflowNames_IsRefusedUnlessSomethingHandlesIt(
        string inner
    )
    {
        var handled = new Counter();
        var store = new MemoryCheckpointStore();
        ExecutorBinding start =
            inner == "executor"
                ? new HandlingExecutor<int?>(handled)
                : ((Action<int?>)(_ => handled.Increment())).BindAsExecutor("function");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            Start("start", Outer(Graph(start)), 1, store: store)
        );

        Assert.Equal(0, handled.Value);
        Assert.Equal(0, store.Writes);
        // A port takes it, and so does a handler for every type beside the one for int?.
        var port = Graph(RequestPort.Create<int?, string>("port").BindAsExecutor());
        Assert.Single(Requests(await Start("start", port, 1)));
        var both = new CatchAllExecutor(handled, namesANullable: true);
        await Start("start", Outer(Graph(both)), 1);
        Assert.Equal(1, handled.Value);
    }

    public static TheoryData<ExecutorBinding, object> DroppedVariantInputs =>
        new()
        {
            { ((Action<object[]>)(_ => { })).BindAsExecutor("function"), new string[1] },
            {
                ((Action<Func<object>>)(_ => { })).BindAsExecutor("function"),
                (Func<string>)(() => "input")
            },
        };

    // MAF passes these on, and the run in the sub-workflow then finds no handler.
    [Theory]
    [MemberData(nameof(DroppedVariantInputs), DisableDiscoveryEnumeration = true)]
    public async Task Input_ThatIsAnArrayOrDelegateOfAMoreDerivedType_IsRefusedForAFunction(
        ExecutorBinding function,
        object input
    )
    {
        var store = new MemoryCheckpointStore();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            Start("start", Outer(Graph(function)), input, store: store)
        );

        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task Input_ThatFitsAVariantInterface_ReachesAFunctionOfASubWorkflow()
    {
        var handled = new Counter();
        var function = ((Action<IEnumerable<object>>)(_ => handled.Increment())).BindAsExecutor(
            "function"
        );

        await Start("start", Outer(Graph(function)), new List<string> { "input" });

        Assert.Equal(1, handled.Value);
    }

    // MAF configures an executor once and keeps the result, also when it refuses the input.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Protocol_OfAnExecutorInstanceThatRefusedAnInput_IsConfiguredOnceAndReused(
        bool inASubWorkflow
    )
    {
        var handled = new Counter();
        var configured = new Counter();
        var executor = new HandlingExecutor<Request>(handled, configured: configured);

        await Assert.ThrowsAsync<ArgumentException>(() => Start("start", Build(), 1));

        Assert.Equal(1, configured.Value);

        await Start("start", Build(), new Request());

        Assert.Equal(1, handled.Value);
        Assert.Equal(1, configured.Value);

        Workflow Build() => inASubWorkflow ? Outer(Graph(executor)) : Graph(executor);
    }

    // MAF gives a response to the run and not to the start, so it isn't checked.
    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Input_ThatIsAResponse_IsLeftToMaf(string start)
    {
        var response = ForwardedRequest().CreateResponse("yes");

        await Assert.ThrowsAsync<WorkflowTurnFailedException>(() =>
            Start(start, Outer(Graph(new CatchAllExecutor(new Counter()))), response)
        );
        Assert.Empty(Requests(await Start(start, PortGraph(), new PortableValue(response))));
    }

    // MAF passes an input on only to a start that names its type, which neither a catch-all nor
    // another sub-workflow does. When MAF handles one of these, the refusal has to go.
    [Theory]
    [InlineData("checkpoint-free", "catch-all")]
    [InlineData("checkpoint-free", "sub-workflow")]
    [InlineData("start", "catch-all")]
    [InlineData("start", "sub-workflow")]
    public async Task Input_ForASubWorkflowThatMafPassesNothingOnTo_IsRefused(
        string start,
        string inner
    )
    {
        var handled = new Counter();

        await using (
            var native =
                start == "start"
                    ? await InProcessExecution.RunStreamingAsync(
                        Graph(),
                        new Request(),
                        CheckpointManager.CreateJson(new MemoryCheckpointStore()),
                        cancellationToken: Token
                    )
                    : await InProcessExecution.RunStreamingAsync(
                        Graph(),
                        new Request(),
                        cancellationToken: Token
                    )
        )
        {
            await foreach (var _ in native.WatchStreamAsync(false, Token)) { }
        }

        Assert.Equal(0, handled.Value);
        await Assert.ThrowsAsync<ArgumentException>(() => Start(start, Graph(), new Request()));

        Workflow Graph() =>
            Outer(
                inner == "catch-all"
                    ? WorkflowInputTests.Graph(new CatchAllExecutor(handled))
                    : Outer(Inner("executor", handled), "inner-sub")
            );
    }

    // Only the factory knows the types, so the turn runs as MAF runs it.
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task Input_ForASubWorkflowThatStartsWithAFactory_IsNeverRefused(
        bool wrongType,
        int expected
    )
    {
        var handled = new Counter();
        var graph = Outer(Graph(Factory(new Counter(), handled)));

        await Start<object>("start", graph, wrongType ? 1 : new Request());

        Assert.Equal(expected, handled.Value);
    }

    [Theory]
    [InlineData("factory")]
    [InlineData("port")]
    [InlineData("sub-workflow")]
    [InlineData("sub-workflow with a factory")]
    public async Task Factories_InAStartedWorkflow_RunAsOftenAsInMaf(string first)
    {
        var native = new Counter();
        await using (
            var run = await InProcessExecution.RunStreamingAsync(
                Graph(native),
                new Request(),
                CheckpointManager.CreateJson(new MemoryCheckpointStore()),
                cancellationToken: Token
            )
        )
        {
            await foreach (var _ in run.WatchStreamAsync(false, Token)) { }
        }

        var started = new Counter();
        await Start("start", Graph(started), new Request());

        Assert.Equal(native.Value, started.Value);

        Workflow Graph(Counter created)
        {
            var start = first switch
            {
                "factory" => Factory(created, new Counter()),
                "port" => Port(),
                "sub-workflow" => OutputFromAFactory(created).BindAsExecutor("sub"),
                _ => WorkflowInputTests
                    .Graph(Factory(created, new Counter()))
                    .BindAsExecutor("sub"),
            };
            var next = Factory(created, new Counter(), "next");
            return new WorkflowBuilder(start).AddEdge(start, next).WithOutputFrom(next).Build();
        }
    }

    [Fact]
    public async Task Factories_OfARefusedStart_DoNotRun()
    {
        var created = new Counter();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            Start("start", Outer(OutputFromAFactory(created)), 1)
        );

        Assert.Equal(0, created.Value);
    }

    [Fact]
    public async Task Graph_RefusedByTheStartOfASubWorkflow_CanStillBeStarted()
    {
        var handled = new Counter();
        var graph = Outer(Inner("executor", handled));
        await Assert.ThrowsAsync<ArgumentException>(() => Start("start", graph, 1));

        await Start("start", graph, new Request());

        Assert.Equal(1, handled.Value);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<PortableValue> ReplayedAsync()
    {
        var store = new MemoryCheckpointStore();
        var events = await NativeWorkflowExecution.StartAsync(
            PortGraph(),
            new Request(),
            store,
            cancellationToken: Token
        );
        await using var run = await InProcessExecution.ResumeStreamingAsync(
            PortGraph(),
            events.OfType<SuperStepCompletedEvent>().Last().CompletionInfo!.Checkpoint!,
            CheckpointManager.CreateJson(store),
            Token
        );
        await foreach (var item in run.WatchStreamAsync(false, Token))
        {
            if (item is RequestInfoEvent replayed)
                return replayed.Request.Data;
        }

        throw new InvalidOperationException("MAF replayed no request.");
    }

    private static IEnumerable<RequestInfoEvent> Requests(IEnumerable<WorkflowEvent> events) =>
        events.OfType<RequestInfoEvent>();

    private static Workflow Graph(ExecutorBinding start) => new WorkflowBuilder(start).Build();

    private static Workflow PortGraph() => Graph(Port());

    private static ExecutorBinding Port(string id = "port", bool wrapped = true) =>
        RequestPort.Create<Request, string>(id).BindAsExecutor(wrapped);

    private static ExternalRequest ForwardedRequest() =>
        ExternalRequest.Create(RequestPort.Create<Request, string>("other"), new Request());

    // The outer port shows a request of the sub-workflow.
    private static Workflow Outer(Workflow inner, string id = "sub")
    {
        var start = inner.BindAsExecutor(id);
        return new WorkflowBuilder(start).AddEdge(start, Port("outer")).Build();
    }

    private static Workflow Inner(string start, Counter handled) =>
        Graph(
            start switch
            {
                "executor" => new HandlingExecutor<Request>(handled),
                "function" => ((Action<Request>)(_ => handled.Increment())).BindAsExecutor(
                    "function"
                ),
                "port" => Port(),
                _ => throw new ArgumentOutOfRangeException(nameof(start)),
            }
        );

    private static ExecutorBinding Factory(
        Counter created,
        Counter handled,
        string id = "handling"
    ) =>
        (
            (Func<string, string, ValueTask<HandlingExecutor<Request>>>)(
                (name, _) =>
                {
                    created.Increment();
                    return ValueTask.FromResult(new HandlingExecutor<Request>(handled, name));
                }
            )
        ).BindExecutor(id);

    // MAF asks the executors with an output for their types when it makes the sub-workflow.
    private static Workflow OutputFromAFactory(Counter created)
    {
        var start = new HandlingExecutor<Request>(new Counter(), "first");
        var output = Factory(created, new Counter(), "output");
        return new WorkflowBuilder(start).AddEdge(start, output).WithOutputFrom(output).Build();
    }

    private static Workflow CopyOf(string copied, Counter created, Counter handled)
    {
        if (copied == "port with two factories")
        {
            var port = Port();
            Func<string, ValueTask<Executor>> first = _ =>
            {
                created.Increment();
                return ValueTask.FromResult<Executor>(new HandlingExecutor<int>(handled));
            };
            return Graph(port with { FactoryAsync = first + port.FactoryAsync });
        }

        // MAF asks for the types without a session, and runs the executor of the session.
        var factory = (
            (Func<string, string, ValueTask<Executor>>)(
                (id, session) =>
                {
                    created.Increment();
                    return ValueTask.FromResult<Executor>(
                        session.Length == 0
                            ? new HandlingExecutor<int>(handled, id)
                            : new HandlingExecutor<Request>(handled, id)
                    );
                }
            )
        ).BindExecutor("function");
        var function = ((Action<Request>)(_ => { })).BindAsExecutor("function");
        return Outer(Graph(function with { FactoryAsync = factory.FactoryAsync }));
    }

    private static Task<IReadOnlyList<WorkflowEvent>> Start<TInput>(
        string start,
        Executor executor,
        TInput input,
        IWorkflowEventObserver? observer = null
    )
        where TInput : notnull => Start(start, Graph(executor), input, observer);

    private static Task<IReadOnlyList<WorkflowEvent>> Start<TInput>(
        string start,
        Workflow graph,
        TInput input,
        IWorkflowEventObserver? observer = null,
        MemoryCheckpointStore? store = null
    )
        where TInput : notnull =>
        start switch
        {
            "checkpoint-free" => NativeWorkflowExecution.StartWithoutCheckpointsAsync(
                graph,
                input,
                observer,
                Token
            ),
            "start" => NativeWorkflowExecution.StartAsync(
                graph,
                input,
                store ?? new MemoryCheckpointStore(),
                observer,
                cancellationToken: Token
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(start)),
        };

    private class Request;

    private sealed class UrgentRequest : Request;

    private sealed class Counter
    {
        private int _value;

        public int Value => Volatile.Read(ref _value);

        public void Increment() => Interlocked.Increment(ref _value);
    }

    private sealed class HandlingExecutor<TInput>(
        Counter handled,
        string id = "handling",
        Counter? configured = null
    ) : Executor<TInput>(id)
    {
        protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocolBuilder)
        {
            configured?.Increment();
            return base.ConfigureProtocol(protocolBuilder);
        }

        public override ValueTask HandleAsync(
            TInput input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            handled.Increment();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CatchAllExecutor(
        Counter handled,
        Action<PortableValue>? read = null,
        bool namesANullable = false
    ) : Executor("catch-all")
    {
        protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocolBuilder) =>
            protocolBuilder.ConfigureRoutes(routes =>
            {
                routes.AddCatchAll(
                    (value, _, _) =>
                    {
                        read?.Invoke(value);
                        handled.Increment();
                        return ValueTask.CompletedTask;
                    }
                );
                if (namesANullable)
                    routes.AddHandler<int?>((_, _) => { });
            });
    }

    private sealed class LateNamingExecutor(Counter handled) : Executor("late")
    {
        protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocolBuilder) =>
            protocolBuilder.ConfigureRoutes(routes =>
                routes.AddCatchAll((_, _) => handled.Increment())
            );

        protected override ValueTask InitializeAsync(
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            return InitializeAsync<Request>(context, cancellationToken);
        }

        // Has the name and the parameters of the override.
        private ValueTask InitializeAsync<T>(
            IWorkflowContext context,
            CancellationToken cancellationToken
        )
        {
            InputTypes.Add(typeof(T));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class InitializedExecutor() : Executor<Request>("initialized")
    {
        protected override ValueTask InitializeAsync(
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            InputTypes.Add(typeof(int));
            return ValueTask.CompletedTask;
        }

        public override ValueTask HandleAsync(
            Request message,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) => ValueTask.CompletedTask;
    }

    private sealed class UnreadableAgent()
        : DelegatingAIAgent(new ChatClientAgent(new ScriptedClient()))
    {
        public override string? Name => throw new InvalidOperationException("The agent was read.");
    }

    private sealed record PortWithAFactory : RequestPortBinding
    {
        public PortWithAFactory(RequestPort port, Executor executor)
            : base(port)
        {
            FactoryAsync = _ => ValueTask.FromResult(executor);
        }
    }

    private sealed class CountingStore : JsonCheckpointStore
    {
        public int Created { get; private set; }

        public override ValueTask<CheckpointInfo> CreateCheckpointAsync(
            string sessionId,
            JsonElement value,
            CheckpointInfo? parent = null
        )
        {
            Created++;
            return ValueTask.FromResult(new CheckpointInfo(sessionId, Guid.NewGuid().ToString()));
        }

        public override ValueTask<JsonElement> RetrieveCheckpointAsync(
            string sessionId,
            CheckpointInfo key
        ) => throw new NotSupportedException();

        public override ValueTask<IEnumerable<CheckpointInfo>> RetrieveIndexAsync(
            string sessionId,
            CheckpointInfo? withParent = null
        ) => throw new NotSupportedException();
    }
}
