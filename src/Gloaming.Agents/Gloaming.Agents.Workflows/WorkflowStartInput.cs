using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.Workflows;

// A request port and a sub-workflow have a handler for every type, which drops what it can't use, so
// MAF starts the turn whatever the input is. What they can use is read from the executor that the
// binding really makes, because a copied or derived binding can describe another one. Only MAF's own
// factories run for that. Whatever can't be told for sure is let through.
internal static class WorkflowStartInput
{
    private static readonly ExecutorBinding Function = (
        (Action<object>)(static _ => { })
    ).BindAsExecutor("function");

    private static readonly ExecutorBinding SubWorkflow = new WorkflowBuilder(Function)
        .Build()
        .BindAsExecutor("sub-workflow");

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
        if (start is RequestPortBinding)
        {
            // At this place a port takes every ExternalRequest, whatever its binding allows.
            return input is not ExternalRequest
                && await ExecutorAsync(start) is { } port
                && !Names(port, input);
        }

        // The raw value is the workflow of the factory, also in a copy with another workflow.
        if (
            start is not SubworkflowBinding sub
            || !HasFactoryOf(sub, SubWorkflow)
            || !ReferenceEquals(sub.RawValue, sub.WorkflowInstance)
        )
            return false;

        // MAF passes on what the inner start names, which a handler for every type doesn't do, and
        // the inner run then takes it by its runtime type. An inner sub-workflow names nothing.
        var inner = Start(sub.WorkflowInstance);
        return HasFactoryOf(inner, SubWorkflow)
            || await ExecutorAsync(inner) is { } executor
                && !(Names(executor, input) && executor.CanHandle(input.GetType()));
    }

    private static bool Names(Executor executor, object input) =>
        executor.InputTypes.Any(x => x.IsInstanceOfType(input));

    // Null unless the factory is one of MAF's that only returns or wraps what the binding holds.
    private static async Task<Executor?> ExecutorAsync(ExecutorBinding binding)
    {
        var native = binding switch
        {
            RequestPortBinding port => new RequestPortBinding(port.Port),
            ExecutorInstanceBinding executor => new ExecutorInstanceBinding(
                executor.ExecutorInstance
            ),
            AIAgentBinding agent => new AIAgentBinding(agent.Agent, agent.Options),
            // MAF's binding of a function has the same factory method as one of a factory.
            { IsSharedInstance: true } when binding.GetType() == Function.GetType() => Function,
            _ => null,
        };
        return native is not null && HasFactoryOf(binding, native)
            ? await binding.FactoryAsync!(string.Empty)
            : null;
    }

    private static bool HasFactoryOf(ExecutorBinding binding, ExecutorBinding native) =>
        binding.FactoryAsync is { } factory && factory.Method == native.FactoryAsync!.Method;

    private static ExecutorBinding Start(Workflow graph) =>
        graph.ReflectExecutors()[graph.StartExecutorId];
}
