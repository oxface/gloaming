using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.EventPersistence;

public static class OutboxJourney
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync(
        string databaseConnection,
        Uri broker,
        TextWriter output,
        CancellationToken cancellationToken
    )
    {
        var factory = new ConnectionFactory { Uri = broker, AutomaticRecoveryEnabled = false };
        await using var connection = await factory.CreateConnectionAsync(cancellationToken);
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true
            ),
            cancellationToken
        );
        // Consumer-owned topology, not library registration or a startup migration.
        await channel.QueueDeclareAsync(
            "inventory.reservation-outcomes",
            durable: true,
            exclusive: false,
            autoDelete: false,
            cancellationToken: cancellationToken
        );
        var services = DemoComposition.CreateServices(databaseConnection);
        services.AddSingleton(DemoOrganizations.Admitted());
        services.AddStockReservationInbox();
        services.AddScoped(_ => new InventoryRabbitMqPublisher(channel));
        services.AddPostgresOutboxDispatcher<InventoryDbContext, InventoryRabbitMqPublisher>(
            InventoryDbContext.Outbox,
            new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5))
        );
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        Guid id = Guid.NewGuid();
        await using (var scope = Scope(provider))
        {
            var database = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            await database.Database.MigrateAsync(cancellationToken);
            await using var transaction = await database.Database.BeginTransactionAsync(
                cancellationToken
            );
            var commands = scope.ServiceProvider.GetRequiredService<IStockPositionCommands>();
            RequireChanged(
                await commands.OpenAsync(
                    new(id, Guid.NewGuid(), Guid.NewGuid(), "EA"),
                    cancellationToken
                )
            );
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        await using (var scope = Scope(provider))
        {
            var database = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(
                cancellationToken
            );
            RequireChanged(
                await scope
                    .ServiceProvider.GetRequiredService<IStockPositionCommands>()
                    .ReceiveAsync(new(id, 1, [new StockReceipt(5)]), cancellationToken)
            );
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        // Only an admitted workflow command stages a reply; a direct stock command is not a request.
        await ReserveThroughAdmittedCommandAsync(
            provider,
            "wholesale-alpha",
            id,
            2,
            2,
            cancellationToken
        );

        // Privileged table-wide dispatch does not impersonate the owner of every message it drains.
        await using var dispatch = provider.CreateAsyncScope();
        var result = await dispatch.ServiceProvider.DispatchNextAsync<InventoryDbContext>(
            cancellationToken
        );
        output.WriteLine(
            $"inventory reservation: state/events/outbox committed; RabbitMQ dispatch={result}"
        );
    }

    /// <summary>Handles one admitted reservation command in the caller's committed transaction.</summary>
    public static async Task<IncomingMessage> ReserveThroughAdmittedCommandAsync(
        IServiceProvider provider,
        string organization,
        Guid stockPositionId,
        long expectedVersion,
        decimal quantity,
        CancellationToken cancellationToken
    )
    {
        var request = new IncomingMessage(
            Guid.NewGuid(),
            "sales",
            "inventory.reserve-stock",
            1,
            JsonSerializer.SerializeToElement(
                new ReserveStockV1(Guid.NewGuid(), stockPositionId, expectedVersion, quantity),
                WireJson
            ),
            organization,
            Guid.NewGuid().ToString("D")
        );
        // The handler establishes tenancy and its system actor from the admitted command.
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        await scope
            .ServiceProvider.GetRequiredKeyedService<IInboxHandler<InventoryDbContext>>(
                StockReservationAdmission.Subscription
            )
            .HandleAsync(
                new InboxDelivery(request, transaction.GetDbTransaction()),
                cancellationToken
            );
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return request;
    }

    private static void RequireChanged(StockPositionChangeResult result)
    {
        if (result is not StockPositionChangeResult.Changed)
            throw new InvalidOperationException(
                "The finite outbox journey expected an accepted stock command."
            );
    }

    private static AsyncServiceScope Scope(ServiceProvider provider)
    {
        var scope = provider.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId("wholesale-alpha")));
        return scope;
    }
}
