namespace Gloaming.ArchitectureTests;

// The exceptions to the Delegates, Tuples and Attributes rules, one reason each. An entry is either
// kept for good or names the issue that removes the member; that change deletes its entries.
public sealed partial class PublicApiShapeTests
{
    private const string Selector =
        "kept, kind 4: a pure selector of at most one argument that Gloaming calls synchronously";

    private const string InputFactory =
        "kept: a factory, so each repetition gets a fresh input instead of sharing a mutable one";

    private const string OccurrenceEnvelope =
        "kept: builds the consumer's envelope for one occurrence";

    private const string WorkflowHandler =
        "kept by the maintainer: builder handlers follow the minimal-API idiom, and "
        + "consumers pass method groups";

    private const string EndpointMetadata =
        "kept: ASP.NET Core endpoint metadata is attribute-shaped, as AuthorizeAttribute is";

    private static readonly IReadOnlyDictionary<string, string> Allowed = new Dictionary<
        string,
        string
    >(StringComparer.Ordinal)
    {
        // Gloaming.EntityFrameworkCore
        [
            "Delegates: Gloaming.EntityFrameworkCore.PartitionedRecordsServiceCollectionExtensions.AddPartitionedRecordsSaveGuard<TContext>(services, partitionKey) parameter partitionKey: delegate"
        ] = Selector,
        // Gloaming.Evaluations
        [
            "Delegates: Gloaming.Evaluations.EvaluationCase<TInput,TOutput>..ctor(Id, CreateInput, Expected, Tags) parameter CreateInput: delegate"
        ] = InputFactory,
        ["Delegates: Gloaming.Evaluations.EvaluationCase<TInput,TOutput>.CreateInput: delegate"] =
            InputFactory,
        // Gloaming.EventReactions.*
        [
            "Delegates: Gloaming.EventReactions.EntityFrameworkCore.EventReactionRegistration<TContext,TModule>.CollectFrom<TEntity>(selectEvents) parameter selectEvents: delegate"
        ] = Selector + "; the alternative makes domain entities implement a Gloaming interface",
        // Gloaming.Messaging.*
        [
            "Delegates: Gloaming.Messaging.IRecurringIntents<TStore>.PlanAsync(transaction, key, calendar, missed, observedAt, maxExamined, envelope, cancellationToken) parameter envelope: delegate"
        ] = OccurrenceEnvelope,
        [
            "Delegates: Gloaming.Messaging.StorageAuthoring.RecurringIntents<TStore>.PlanAsync(transaction, key, calendar, missed, observedAt, maxExamined, envelope, cancellationToken) parameter envelope: delegate"
        ] = OccurrenceEnvelope,
        [
            "Delegates: Gloaming.Messaging.WorkflowBuilder<TStart,TState>.OnReply<TReply>(continuationName, messageName, schemaVersion, handler) parameter handler: delegate"
        ] = WorkflowHandler,
        [
            "Delegates: Gloaming.Messaging.WorkflowBuilder<TStart,TState>.OnSignal<TSignal>(continuationName, handler) parameter handler: delegate"
        ] = WorkflowHandler,
        [
            "Delegates: Gloaming.Messaging.WorkflowBuilder<TStart,TState>.StartWith(start) parameter start: delegate"
        ] = WorkflowHandler,
        // Gloaming.Tenancy.AspNetCore
        ["Attributes: Gloaming.Tenancy.AspNetCore.TenantRequirementAttribute: custom attribute"] =
            EndpointMetadata,
    };
}
