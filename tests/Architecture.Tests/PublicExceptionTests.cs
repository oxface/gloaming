using System.Reflection;

namespace Gloaming.ArchitectureTests;

// Enforces the Exception types rule of docs/conventions/dotnet.md on every public exception of
// every shipping package.
public sealed class PublicExceptionTests
{
    // Every public exception and the BCL type it refines, so that adding one or changing its base
    // is a reviewed decision.
    private static readonly IReadOnlyDictionary<string, Type> Bases = new Dictionary<string, Type>(
        StringComparer.Ordinal
    )
    {
        // A conflict with current state, or a state the operation requires and lacks.
        ["Gloaming.ActorIdentity.IdentifiedActorRequiredException"] =
            typeof(InvalidOperationException),
        ["Gloaming.Agents.EntityFrameworkCore.AgentHistorySnapshotTooLargeException"] =
            typeof(InvalidOperationException),
        ["Gloaming.Agents.Workflows.EntityFrameworkCore.AgentCheckpointTooLargeException"] =
            typeof(InvalidOperationException),
        ["Gloaming.CommandReceipts.CommandReceiptConflictException"] =
            typeof(InvalidOperationException),
        ["Gloaming.Evaluations.EvaluationCallLimitException"] = typeof(InvalidOperationException),
        ["Gloaming.EventSourcing.FeedEventTooLargeException"] = typeof(InvalidOperationException),
        ["Gloaming.EventSourcing.StreamVersionMismatchException"] =
            typeof(InvalidOperationException),
        ["Gloaming.Messaging.ContributionConflictException"] = typeof(InvalidOperationException),
        ["Gloaming.Messaging.InboxMessageConflictException"] = typeof(InvalidOperationException),
        ["Gloaming.Tenancy.EntityFrameworkCore.TenantOwnershipException"] =
            typeof(InvalidOperationException),
        ["Gloaming.Tenancy.TenantRequiredException"] = typeof(InvalidOperationException),
        // Input or stored data that is not valid.
        ["Gloaming.ActorIdentity.AspNetCore.HttpActorResolutionException"] = typeof(Exception),
        ["Gloaming.Events.History.EventHistoryException"] = typeof(Exception),
        ["Gloaming.Events.Serialization.EventDecodingException"] = typeof(Exception),
        ["Gloaming.Messaging.MessageEnvelopeException"] = typeof(Exception),
        ["Gloaming.Tenancy.AspNetCore.HttpTenantResolutionException"] = typeof(Exception),
        // A wrapped failure of delegated work, or an outcome that was not confirmed.
        ["Gloaming.Agents.Workflows.WorkflowTurnFailedException"] = typeof(Exception),
        ["Gloaming.EventSourcing.EntityFrameworkCore.CommitNotConfirmedException"] =
            typeof(Exception),
        ["Gloaming.Messaging.InboxFailureAccountingException"] = typeof(Exception),
        ["Gloaming.Messaging.OutboxOutcomeNotConfirmedException"] = typeof(Exception),
        ["Gloaming.Messaging.OutboxClaimNotConfirmedException"] = typeof(Exception),
        ["Gloaming.Messaging.OutboxCompletionException"] = typeof(Exception),
        ["Gloaming.Messaging.OutboxFailureAccountingException"] = typeof(Exception),
        ["Gloaming.Tenancy.EntityFrameworkCore.Postgres.TenantRlsCommitNotConfirmedException"] =
            typeof(Exception),
    };

    [Fact]
    public void PublicExceptions_AgainstTheReviewedList_MatchItInTypeAndBase()
    {
        string[] expected = Bases.Select(entry => Describe(entry.Key, entry.Value)).ToArray();
        string[] actual = Exceptions()
            .Select(type => Describe(type.FullName!, type.BaseType!))
            .ToArray();
        string[] differences =
        [
            .. actual.Except(expected).Select(entry => $"not listed: {entry}"),
            .. expected.Except(actual).Select(entry => $"listed, not found: {entry}"),
        ];

        Assert.True(
            differences.Length == 0,
            "Public exceptions differ from the reviewed list (docs/conventions/dotnet.md, Exception types):"
                + Environment.NewLine
                + string.Join(Environment.NewLine, differences)
        );
    }

    [Fact]
    public void PublicExceptions_InShippingPackages_FollowTheSealingConstructorAndReasonNamingRules()
    {
        string[] violations = Exceptions().SelectMany(Violations).ToArray();

        Assert.True(
            violations.Length == 0,
            "Public exception violations (docs/conventions/dotnet.md, Exception types):"
                + Environment.NewLine
                + string.Join(Environment.NewLine, violations)
        );
    }

    private static IEnumerable<string> Violations(Type type)
    {
        const BindingFlags Declared =
            BindingFlags.Public
            | BindingFlags.NonPublic
            | BindingFlags.Instance
            | BindingFlags.DeclaredOnly;

        if (!type.IsSealed)
            yield return $"{type.FullName}: not sealed";

        if (typeof(AggregateException).IsAssignableFrom(type))
            yield return $"{type.FullName}: derives from AggregateException";

        if (type.GetConstructors(Declared).Any(constructor => !constructor.IsPublic))
            yield return $"{type.FullName}: a constructor is not public";

        foreach (var property in type.GetProperties(Declared))
        {
            if (property.PropertyType.IsEnum && property.Name != "Reason")
                yield return $"{type.FullName}.{property.Name}: name the reason enum Reason";
        }
    }

    private static IEnumerable<Type> Exceptions() =>
        RepositoryProjects
            .Packages.Keys.Select(Assembly.Load)
            .SelectMany(assembly => assembly.GetExportedTypes())
            .Where(type => typeof(Exception).IsAssignableFrom(type))
            .OrderBy(type => type.FullName, StringComparer.Ordinal);

    private static string Describe(string type, Type baseType) => $"{type} : {baseType.FullName}";
}
