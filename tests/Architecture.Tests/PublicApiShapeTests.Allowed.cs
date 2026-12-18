namespace Gloaming.ArchitectureTests;

// The exceptions to rules R1 to R3, one reason each. An entry is either kept for good or names
// the board card that removes the member; that card deletes its entries when it merges.
public sealed partial class PublicApiShapeTests
{
    private const string Selector =
        "kept, class (d): a pure selector of at most one argument that Gloaming calls synchronously";

    private const string WorkflowObserver =
        "kept: observers run synchronously and their exceptions abort the turn; an "
        + "IProgress<WorkflowEvent> would post events asynchronously";

    private const string WorkflowHandler =
        "kept by the maintainer (A1): builder handlers follow the minimal-API idiom, and "
        + "consumers pass method groups";

    private const string EndpointMetadata =
        "kept (R3): ASP.NET Core endpoint metadata is attribute-shaped, as AuthorizeAttribute is";

    private const string CapabilityCard =
        "removed by t_e0ea5ad5 (EF capabilities: ISaveCapability<TContext> and the tenant from "
        + "the model's filter)";

    private const string HostingCard =
        "removed by t_69b46784 (Hosting: worker seams as interfaces, one inbox failure policy per "
        + "store, dead-letter page records)";

    private const string InterfacesCard =
        "removed by t_39993332 (Evaluations and event reactions: named interfaces instead of "
        + "strategy delegates)";

    private const string WorkflowsCard =
        "removed by t_1432b6d8 (Workflows and RabbitMQ: typed workflow failure, observers, "
        + "OpenAsync options)";

    private static readonly IReadOnlyDictionary<string, string> Allowed = new Dictionary<
        string,
        string
    >(StringComparer.Ordinal)
    {
        // Gloaming.Agents.*, Gloaming.Conversations.EntityFrameworkCore
        [
            "R1 Gloaming.Agents.EntityFrameworkCore.AgentHistoryCapabilityRegistration.AddAgentHistoryValidation<TContext>(services, partitionKey) parameter partitionKey: delegate"
        ] = Selector,
        [
            "R1 Gloaming.Agents.Workflows.EntityFrameworkCore.AgentCheckpointsCapabilityRegistration.AddAgentCheckpointsValidation<TContext>(services, partitionKey) parameter partitionKey: delegate"
        ] = Selector,
        [
            "R1 Gloaming.Conversations.EntityFrameworkCore.ConversationTranscriptCapabilityRegistration.AddConversationTranscriptValidation<TContext>(services, partitionKey) parameter partitionKey: delegate"
        ] = Selector,
        [
            "R1 Gloaming.Agents.Workflows.NativeWorkflowExecution.ResumeAsync<TRequest,TResponse>(graph, head, checkpoints, requestId, response, observe, cancellationToken) parameter observe: delegate"
        ] = WorkflowObserver,
        [
            "R1 Gloaming.Agents.Workflows.NativeWorkflowExecution.StartAsync<TInput>(graph, input, checkpoints, observe, cancellationToken) parameter observe: delegate"
        ] = WorkflowObserver,
        [
            "R1 Gloaming.Agents.Workflows.NativeWorkflowExecution.StartWithoutCheckpointsAsync<TInput>(graph, input, observe, cancellationToken) parameter observe: delegate"
        ] = WorkflowObserver,
        // Gloaming.EntityFrameworkCore
        [
            "R1 Gloaming.EntityFrameworkCore.CapabilityAuthoring.ParticipantValues.Matches(actual, expected, comparison) parameter comparison: delegate"
        ] = CapabilityCard,
        [
            "R1 Gloaming.EntityFrameworkCore.CapabilityAuthoring.ParticipantValues.MatchesExceptGenerated(actual, expected, comparison) parameter comparison: delegate"
        ] = CapabilityCard,
        [
            "R1 Gloaming.EntityFrameworkCore.CapabilityAuthoring.ParticipationScope<TProposal>.Verify(inspect) parameter inspect: delegate"
        ] = CapabilityCard,
        [
            "R1 Gloaming.EntityFrameworkCore.CapabilityAuthoring.ParticipationScope<TProposal>.VerifyAsync(inspect, cancellationToken) parameter inspect: delegate"
        ] = CapabilityCard,
        [
            "R1 Gloaming.EntityFrameworkCore.CapabilityAuthoring.PartitionedRecords.ValidateTracked<TRecord>(database, partitionOf, partitionKey) parameter partitionKey: delegate"
        ] = CapabilityCard,
        [
            "R1 Gloaming.EntityFrameworkCore.CapabilityAuthoring.PartitionedRecords.ValidateTracked<TRecord>(database, partitionOf, partitionKey) parameter partitionOf: delegate"
        ] = CapabilityCard,
        [
            "R1 Gloaming.EntityFrameworkCore.CapabilityAuthoring.PropertyComparison: custom delegate type"
        ] = CapabilityCard,
        [
            "R1 Gloaming.EntityFrameworkCore.CapabilityAuthoring.StoredParticipant..ctor(Entry, Comparison, Read) parameter Comparison: delegate"
        ] = CapabilityCard,
        [
            "R1 Gloaming.EntityFrameworkCore.CapabilityAuthoring.StoredParticipant.Comparison: delegate"
        ] = CapabilityCard,
        [
            "R1 Gloaming.EntityFrameworkCore.CapabilityConfiguration.TryAddGloamingCapability<TContext>(services, key, phase, execute, executeAsync) parameter execute: delegate"
        ] = CapabilityCard,
        [
            "R1 Gloaming.EntityFrameworkCore.CapabilityConfiguration.TryAddGloamingCapability<TContext>(services, key, phase, execute, executeAsync) parameter executeAsync: delegate"
        ] = CapabilityCard,
        // Gloaming.Evaluations
        [
            "R1 Gloaming.Evaluations.EvaluationCase<TInput,TOutput>..ctor(Id, CreateInput, Expected, Tags) parameter CreateInput: delegate"
        ] = Selector + "; each repetition gets a fresh input instead of sharing a mutable one",
        ["R1 Gloaming.Evaluations.EvaluationCase<TInput,TOutput>.CreateInput: delegate"] =
            Selector + "; each repetition gets a fresh input instead of sharing a mutable one",
        [
            "R1 Gloaming.Evaluations.EvaluationCheck<TInput,TOutput>..ctor(Id, Version, MetricNames, EvaluateAsync, IsJudge) parameter EvaluateAsync: delegate"
        ] = InterfacesCard,
        ["R1 Gloaming.Evaluations.EvaluationCheck<TInput,TOutput>.EvaluateAsync: delegate"] =
            InterfacesCard,
        [
            "R1 Gloaming.Evaluations.EvaluationTarget<TInput,TOutput>..ctor(Id, Version, Kind, ExecuteAsync, Metadata) parameter ExecuteAsync: delegate"
        ] = InterfacesCard,
        ["R1 Gloaming.Evaluations.EvaluationTarget<TInput,TOutput>.ExecuteAsync: delegate"] =
            InterfacesCard,
        ["R1 Gloaming.Evaluations.EvaluationRunOptions.FailureObserver: delegate"] = WorkflowsCard,
        // Gloaming.EventReactions.*
        [
            "R1 Gloaming.EventReactions.EntityFrameworkCore.EventReactionRegistration<TContext,TModule>.CollectFrom<TEntity>(selectEvents) parameter selectEvents: delegate"
        ] = Selector + "; the alternative makes domain entities implement a Gloaming interface",
        [
            "R1 Gloaming.EventReactions.EntityFrameworkCore.EventReactionRegistration<TContext,TModule>.CollectSources(collect) parameter collect: delegate"
        ] = InterfacesCard,
        [
            "R1 Gloaming.EventReactions.EventReactionDispatcher<TModule>.Dispatch(collectSources) parameter collectSources: delegate"
        ] = InterfacesCard,
        [
            "R1 Gloaming.EventReactions.EventReactionDispatcher<TModule>.DispatchAsync(collectSources, cancellationToken) parameter collectSources: delegate"
        ] = InterfacesCard,
        // Gloaming.EventSourcing.EntityFrameworkCore.Postgres
        [
            "R1 Gloaming.EventSourcing.EntityFrameworkCore.Postgres.ProjectionGeneration<TContext>..ctor(name, generation, definitionId, apply) parameter apply: delegate"
        ] = InterfacesCard,
        // Gloaming.Messaging.*
        [
            "R1 Gloaming.Messaging.DeadLetterPageRequest.Page<TItem>(observed, position) parameter position: delegate"
        ] = HostingCard,
        ["R2 Gloaming.Messaging.DeadLetterPageRequest.After: tuple"] = HostingCard,
        [
            "R2 Gloaming.Messaging.DeadLetterPageRequest.Page<TItem>(observed, position) parameter position: tuple"
        ] = HostingCard,
        [
            "R2 Gloaming.Messaging.DeadLetterPageRequest.Page<TItem>(observed, position) return: tuple"
        ] = HostingCard,
        [
            "R1 Gloaming.Messaging.EntityFrameworkCore.EfMessaging.ProcessInTransactionAsync<TContext>(services, step, cancellationToken) parameter step: delegate"
        ] = HostingCard,
        [
            "R1 Gloaming.Messaging.Hosting.InboxServiceCollectionExtensions.AddInboxWorker<TStore>(services, subscriptionKey, options, inTransaction) parameter inTransaction: delegate"
        ] = HostingCard,
        [
            "R1 Gloaming.Messaging.Hosting.OutboxServiceCollectionExtensions.AddOutboxWorker<TStore>(services, options, openConnection) parameter openConnection: delegate"
        ] = HostingCard,
        [
            "R1 Gloaming.Messaging.Postgres.PostgresInboxProcessor<TStore>..ctor(table, options, failurePolicies, logger) parameter failurePolicies: delegate"
        ] = HostingCard,
        [
            "R1 Gloaming.Messaging.SqlServer.SqlServerInboxProcessor<TStore>..ctor(table, options, failurePolicies, logger) parameter failurePolicies: delegate"
        ] = HostingCard,
        [
            "R1 Gloaming.Messaging.Sqlite.SqliteInboxProcessor<TStore>..ctor(table, options, failurePolicies, logger) parameter failurePolicies: delegate"
        ] = HostingCard,
        [
            "R1 Gloaming.Messaging.RabbitMQ.RabbitMqSession.ObserveTerminalShutdown(intentionalStop, onUnexpectedShutdown, logger) parameter onUnexpectedShutdown: delegate"
        ] = WorkflowsCard,
        [
            "R1 Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres.PostgresRecurringIntents<TContext>.PlanAsync(key, definition, observedAt, maximumExamined, envelope, cancellationToken) parameter envelope: delegate"
        ] = Selector,
        [
            "R1 Gloaming.Messaging.Workflows.WorkflowBuilder<TStart,TState>.OnReply<TReply>(continuationName, messageName, schemaVersion, handler) parameter handler: delegate"
        ] = WorkflowHandler,
        [
            "R1 Gloaming.Messaging.Workflows.WorkflowBuilder<TStart,TState>.OnSignal<TSignal>(continuationName, handler) parameter handler: delegate"
        ] = WorkflowHandler,
        [
            "R1 Gloaming.Messaging.Workflows.WorkflowBuilder<TStart,TState>.StartWith(start) parameter start: delegate"
        ] = WorkflowHandler,
        // Gloaming.Persistence.EntityFrameworkCore, Gloaming.Tenancy.AspNetCore
        [
            "R1 Gloaming.Persistence.EntityFrameworkCore.TenantCapabilityRegistration.AddTenantOwnershipValidation<TContext,TKey>(services, requireTenant) parameter requireTenant: delegate"
        ] = CapabilityCard,
        ["R3 Gloaming.Tenancy.AspNetCore.TenantRequirementAttribute: custom attribute"] =
            EndpointMetadata,
    };
}
