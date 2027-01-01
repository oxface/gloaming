using System.Reflection;
using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.Workflows;

// A request port and a sub-workflow have a handler for every type, which drops what it can't use, so
// MAF starts the turn whatever the input is. What they can use is asked of the executor that MAF's own
// factory makes, which a sample of the library identifies. No factory of the application runs, and
// whatever can't be told is let through.
internal static class WorkflowStartInput
{
    private static readonly ExecutorBinding Port = RequestPort
        .Create<object, object>("port")
        .BindAsExecutor();

    private static readonly ExecutorBinding Function = (
        (Action<object>)(static _ => { })
    ).BindAsExecutor("function");

    private static readonly ExecutorBinding Instance = new FunctionExecutor<object>(
        "instance",
        static (_, _, _) => { }
    );

    private static readonly ExecutorBinding SubWorkflow = new WorkflowBuilder(Function)
        .Build()
        .BindAsExecutor("sub-workflow");

    private static readonly ExecutorBinding Agent = new WorkflowBuilder(Function)
        .Build()
        .AsAIAgent()
        .BindAsExecutor();

    public static async Task ThrowIfDroppedAsync(Workflow graph, object input)
    {
        // Looking into a PortableValue can change it, and MAF hands a response to the run itself.
        if (input is PortableValue or ExternalResponse || !await IsDroppedAsync(graph, input))
            return;

        throw new ArgumentException(
            $"The workflow's start '{graph.StartExecutorId}' does not take an input of type {input.GetType()}. "
                + "A request port takes its request type, and a sub-workflow the types that the start in it names.",
            nameof(input)
        );
    }

    private static async Task<bool> IsDroppedAsync(Workflow graph, object input)
    {
        var start = Start(graph);
        if (HasFactoryOf(start, Port))
        {
            // At this place a port takes every ExternalRequest, whatever its binding allows.
            return input is not ExternalRequest && !Names(await MakeAsync(start), input);
        }

        // The raw value is the workflow that the binding was made for, also in a copy with another.
        if (
            start is not SubworkflowBinding sub
            || !HasFactoryOf(sub, SubWorkflow)
            || !ReferenceEquals(sub.RawValue, sub.WorkflowInstance)
        )
            return false;

        // MAF passes on what the inner start names, which a handler for every type alone doesn't do,
        // and the inner run then takes it by its runtime type. An inner sub-workflow names nothing.
        var inner = Start(sub.WorkflowInstance);
        if (HasFactoryOf(inner, SubWorkflow))
            return true;

        // MAF binds a function and a factory of the application with the same method, so this one
        // doesn't run.
        if (HasFactoryOf(inner, Function))
            return FunctionInput(inner) is { } type && !Handles(type, input.GetType());

        if (
            !HasFactoryOf(inner, Port)
            && !HasFactoryOf(inner, Instance)
            && !HasFactoryOf(inner, Agent)
        )
            return false;

        var executor = await MakeAsync(inner);
        return !executor.CanHandle(input.GetType())
            || !Names(executor, input) && !CanNameMoreLater(executor);
    }

    private static bool Names(Executor executor, object input) =>
        executor.InputTypes.Any(x => x.IsInstanceOfType(input));

    // As the inner run looks for a handler: an array or a delegate of a more derived type doesn't
    // count, and neither does an int for int?.
    private static bool Handles(Type type, Type actual) =>
        type.IsInterface
            ? type.IsAssignableFrom(actual)
            : actual == type || actual.IsSubclassOf(type);

    // InputTypes is a set that an executor can still add to when MAF initializes it.
    private static bool CanNameMoreLater(Executor executor) =>
        executor
            .GetType()
            .GetMethod(
                "InitializeAsync",
                genericParameterCount: 0,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                [typeof(IWorkflowContext), typeof(CancellationToken)]
            )
            ?.DeclaringType != typeof(Executor);

    private static Type? FunctionInput(ExecutorBinding binding) =>
        binding is { IsSharedInstance: true, ExecutorType: { IsGenericType: true } type }
        && type.GetGenericTypeDefinition() is var definition
        && (definition == typeof(FunctionExecutor<>) || definition == typeof(FunctionExecutor<,>))
            ? type.GetGenericArguments()[0]
            : null;

    private static ValueTask<Executor> MakeAsync(ExecutorBinding binding) =>
        binding.FactoryAsync!(string.Empty);

    // Combined delegates compare by the last one only, but all of them would run.
    private static bool HasFactoryOf(ExecutorBinding binding, ExecutorBinding sample) =>
        binding.FactoryAsync is { HasSingleTarget: true } factory
        && factory.Method == sample.FactoryAsync!.Method;

    private static ExecutorBinding Start(Workflow graph) =>
        graph.ReflectExecutors()[graph.StartExecutorId];
}
