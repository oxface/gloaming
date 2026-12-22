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
        var properties = RabbitMqEnvelope.ToProperties(message, producer, Activity.Current);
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
            message = RabbitMqEnvelope.Read(delivery.BasicProperties, delivery.Body, producer);
            validate(message, organizations);
        }
        catch (Exception failure)
            when (failure
                    is RabbitMqEnvelopeException
                        or ArgumentException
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
