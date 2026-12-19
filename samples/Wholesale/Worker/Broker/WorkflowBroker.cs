using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Gloaming.Events.Serialization;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.RabbitMQ;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Gloaming.Samples.Wholesale.Worker.Broker;

/// <summary>Native sample routing and acknowledgement. Owns separate channels for concurrent hosted roles.</summary>
public sealed partial class WorkflowBroker : IAsyncDisposable
{
    internal const string IssueStock = "inventory.issue-stock";
    internal const string StockIssues = "inventory.stock-issues";
    internal const string ReserveStock = "inventory.reserve-stock";
    internal const string ReleaseReservation = "inventory.release-reservation";
    internal const string ReservationOutcomes = "inventory.reservation-outcomes";

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(
        false,
        throwOnInvalidBytes: true
    );
    private static readonly string[] Routes =
    [
        IssueStock,
        StockIssues,
        ReserveStock,
        ReleaseReservation,
        ReservationOutcomes,
    ];
    private readonly RabbitMqSession session;
    private readonly IChannel commands;
    private readonly IChannel replies;
    private readonly IReadOnlyDictionary<string, IChannel> intake;
    private readonly string prefix;

    private WorkflowBroker(
        RabbitMqSession session,
        IChannel commands,
        IChannel replies,
        IReadOnlyDictionary<string, IChannel> intake,
        string prefix
    ) =>
        (this.session, this.commands, this.replies, this.intake, this.prefix) = (
            session,
            commands,
            replies,
            intake,
            prefix
        );

    public static async Task<WorkflowBroker> OpenAsync(
        string connectionString,
        string queuePrefix,
        CancellationToken token
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queuePrefix);
        var session = await RabbitMqSession.OpenAsync(
            new ConnectionFactory
            {
                Uri = new Uri(connectionString),
                // Also bounds the internal channel-zero close during disposal.
                ContinuationTimeout = TimeSpan.FromSeconds(5),
            },
            TimeSpan.FromSeconds(5),
            cancellationToken: token
        );
        try
        {
            var publisherOptions = new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true
            );
            var commands = await session.CreateChannelAsync(publisherOptions, token);
            var replies = await session.CreateChannelAsync(publisherOptions, token);
            var intake = new Dictionary<string, IChannel>(StringComparer.Ordinal);
            foreach (string route in Routes)
                intake.Add(route, await session.CreateChannelAsync(cancellationToken: token));

            return new(session, commands, replies, intake, queuePrefix);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public async Task SetupAsync(CancellationToken token)
    {
        foreach (string route in Routes)
            await intake[route]
                .QueueDeclareAsync(
                    Queue(route),
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    cancellationToken: token
                );
    }

    /// <summary>Checks existing topology without creating queues during worker startup.</summary>
    public async Task RequireQueuesAsync(CancellationToken token)
    {
        foreach (string route in Routes)
            await intake[route].QueueDeclarePassiveAsync(Queue(route), token);
    }

    public async Task PublishCommandAsync(OutgoingMessage message, CancellationToken token)
    {
        if (
            message.RouteKey is not (IssueStock or ReserveStock or ReleaseReservation)
            || message.MessageName != message.RouteKey
            || message.SchemaVersion != 1
        )
            throw new InvalidDataException(
                "The Sales publisher accepts only configured Inventory v1 commands."
            );

        await PublishAsync(commands, message, StockIssueMessageAdmission.SalesProducer, token);
    }

    public async Task PublishReplyAsync(OutgoingMessage message, CancellationToken token)
    {
        if (
            !(
                message.RouteKey == StockIssues
                    && message.MessageName
                        is ("inventory.stock-issue-recorded" or "inventory.stock-issue-declined")
                || message.RouteKey == ReservationOutcomes
                    && message.MessageName
                        is ("inventory.reservation-decided" or "inventory.reservation-released")
            )
            || message.SchemaVersion != 1
        )
            throw new InvalidDataException(
                "The Inventory publisher accepts only configured Inventory v1 outcomes."
            );

        await PublishAsync(replies, message, StockIssueReplyAdmission.Producer, token);
    }

    private async Task PublishAsync(
        IChannel channel,
        OutgoingMessage message,
        string producer,
        CancellationToken token
    )
    {
        var current = Activity.Current;
        var properties = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            MessageId = message.MessageId.ToString("D"),
            Type = message.MessageName,
            CorrelationId = message.CorrelationId,
            Headers = new Dictionary<string, object?>
            {
                ["producer-module"] = producer,
                ["schema-version"] = message.SchemaVersion,
                ["owner-key"] = message.TenantKey,
                ["causation-id"] = message.CausationId,
                ["traceparent"] = current?.Id ?? message.TraceParent,
                ["tracestate"] = current is null ? message.TraceState : current.TraceStateString,
            },
        };
        // RabbitMQ does not accept null header values. Optional diagnostics remain optional.
        foreach (
            var key in properties
                .Headers.Where(pair => pair.Value is null)
                .Select(pair => pair.Key)
                .ToArray()
        )
            properties.Headers.Remove(key);

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
        bounded.CancelAfter(TimeSpan.FromSeconds(5));
        await channel.BasicPublishAsync(
            "",
            Queue(message.RouteKey),
            mandatory: true,
            properties,
            Encoding.UTF8.GetBytes(message.Payload.GetRawText()),
            bounded.Token
        );
    }

    /// <summary>Returns true after a delivery is acknowledged or rejected without requeueing.</summary>
    public Task<bool> ReceiveCommandAsync(IServiceScopeFactory scopes, CancellationToken token) =>
        ReceiveAsync<InventoryDbContext>(
            scopes,
            IssueStock,
            StockIssueMessageAdmission.SalesProducer,
            StockIssueMessageAdmission.Subscription,
            (message, organizations) =>
                _ = StockIssueMessageAdmission.Validate(message, organizations),
            token
        );

    public Task<bool> ReceiveReplyAsync(IServiceScopeFactory scopes, CancellationToken token) =>
        ReceiveAsync<SalesDbContext>(
            scopes,
            StockIssues,
            StockIssueReplyAdmission.Producer,
            StockIssueReplyAdmission.Subscription,
            StockIssueReplyAdmission.Validate,
            token
        );

    public Task<bool> ReceiveReservationAsync(
        IServiceScopeFactory scopes,
        CancellationToken token
    ) =>
        ReceiveAsync<InventoryDbContext>(
            scopes,
            ReserveStock,
            "sales",
            StockReservationAdmission.Subscription,
            StockReservationAdmission.Validate,
            token
        );

    public Task<bool> ReceiveReleaseAsync(IServiceScopeFactory scopes, CancellationToken token) =>
        ReceiveAsync<InventoryDbContext>(
            scopes,
            ReleaseReservation,
            "sales",
            StockReservationAdmission.Subscription,
            StockReservationAdmission.Validate,
            token
        );

    public Task<bool> ReceiveReservationReplyAsync(
        IServiceScopeFactory scopes,
        CancellationToken token
    ) =>
        ReceiveAsync<SalesDbContext>(
            scopes,
            ReservationOutcomes,
            "inventory",
            StockReservationReplyAdmission.Subscription,
            StockReservationReplyAdmission.Validate,
            token
        );

    private async Task<bool> ReceiveAsync<TDatabase>(
        IServiceScopeFactory scopes,
        string route,
        string producer,
        string subscription,
        Action<IncomingMessage, AdmittedOrganizations> validate,
        CancellationToken token
    )
        where TDatabase : DbContext
    {
        var channel = intake[route];
        var delivery = await channel.BasicGetAsync(Queue(route), autoAck: false, token);
        if (delivery is null)
            return false;

        string? rejection;
        try
        {
            token.ThrowIfCancellationRequested();

            rejection = await RetainAsync<TDatabase>(
                scopes,
                delivery,
                producer,
                subscription,
                validate,
                token
            );
            if (rejection is null)
                await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, token);
        }
        catch
        {
            // Commit/ack failures can redeliver; inbox delivery identity makes that safe.
            await NackAsync(channel, delivery.DeliveryTag, requeue: true);
            throw;
        }

        if (rejection is not null)
        {
            // Do not switch to requeue if sending the terminal disposition itself fails.
            await NackAsync(channel, delivery.DeliveryTag, requeue: false);
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<ILogger<WorkflowBroker>>() is { } logger)
                DeliveryRejected(logger, route, rejection);
        }

        return true;
    }

    private static async Task<string?> RetainAsync<TDatabase>(
        IServiceScopeFactory scopes,
        BasicGetResult delivery,
        string producer,
        string subscription,
        Action<IncomingMessage, AdmittedOrganizations> validate,
        CancellationToken token
    )
        where TDatabase : DbContext
    {
        await using var scope = scopes.CreateAsyncScope();
        var organizations = scope.ServiceProvider.GetRequiredService<AdmittedOrganizations>();
        IncomingMessage message;
        try
        {
            message = Decode(delivery, producer);
            validate(message, organizations);
        }
        catch (Exception failure)
            when (failure
                    is ArgumentException
                        or InvalidDataException
                        or JsonException
                        or EventDecodingException
            )
        {
            return "invalid-envelope";
        }

        var database = scope.ServiceProvider.GetRequiredService<TDatabase>();
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        var inbox = scope.ServiceProvider.GetRequiredService<IInbox<TDatabase>>();
        try
        {
            await inbox.ReceiveAsync(transaction.GetDbTransaction(), subscription, message, token);
        }
        catch (InboxMessageConflictException)
        {
            return "receipt-conflict";
        }
        catch (JsonException)
        {
            // The inbox refuses a payload beyond its budget before any SQL.
            return "invalid-envelope";
        }
        catch (PostgresException failure)
            when (failure.SqlState
                    is PostgresErrorCodes.CharacterNotInRepertoire
                        or PostgresErrorCodes.UntranslatableCharacter
                        or PostgresErrorCodes.InvalidTextRepresentation
                        or PostgresErrorCodes.NumericValueOutOfRange
            )
        {
            // The fixed inbox INSERT/compare casts the wire JSON to jsonb and stores text metadata.
            return "invalid-inbox-data";
        }

        await transaction.CommitAsync(token);
        return null;
    }

    private static IncomingMessage Decode(BasicGetResult delivery, string producer)
    {
        var properties = delivery.BasicProperties;
        if (
            !Guid.TryParseExact(properties.MessageId, "D", out Guid id)
            || id == Guid.Empty
            || string.IsNullOrWhiteSpace(properties.Type)
            || Header(properties, "producer-module") != producer
            || properties.Headers is null
            || !properties.Headers.TryGetValue("schema-version", out var schema)
            || schema is not int version
            || version <= 0
        )
            throw new InvalidDataException("The bound workflow delivery metadata is invalid.");

        // The byte parser can defer string decoding until the retained envelope clones the JSON.
        _ = StrictUtf8.GetCharCount(delivery.Body.Span);
        using var document = JsonDocument.Parse(delivery.Body);
        return new(
            id,
            producer,
            properties.Type,
            version,
            document.RootElement,
            Header(properties, "owner-key"),
            properties.CorrelationId,
            Header(properties, "causation-id"),
            Header(properties, "traceparent"),
            Header(properties, "tracestate")
        );
    }

    private static async Task NackAsync(IChannel channel, ulong deliveryTag, bool requeue)
    {
        // Allow settlement during host cancellation, bounded independently of the stopping token.
        using var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await channel.BasicNackAsync(deliveryTag, multiple: false, requeue, settlement.Token);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Workflow intake rejected on {Route}: {Reason}."
    )]
    private static partial void DeliveryRejected(ILogger logger, string route, string reason);

    private string Queue(string route) => prefix + "." + route;

    private static string? Header(IReadOnlyBasicProperties properties, string name) =>
        (
            properties.Headers is not null && properties.Headers.TryGetValue(name, out var value)
                ? value
                : null
        ) switch
        {
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            string text => text,
            _ => null,
        };

    public async Task DeleteQueuesAsync(CancellationToken token)
    {
        foreach (string route in Routes)
            await intake[route].QueueDeleteAsync(Queue(route), cancellationToken: token);
    }

    public ValueTask DisposeAsync() => session.DisposeAsync();
}

public sealed class SalesCommandPublisher(WorkflowBroker broker) : IMessagePublisher
{
    public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken) =>
        broker.PublishCommandAsync(message, cancellationToken);
}

public sealed class InventoryReplyPublisher(WorkflowBroker broker) : IMessagePublisher
{
    public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken) =>
        broker.PublishReplyAsync(message, cancellationToken);
}
