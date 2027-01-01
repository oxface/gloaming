using System.Collections.Concurrent;
using System.Data.Common;
using Gloaming.ActorIdentity;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tenancy;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.ContextCompositionTests;

// The hosted worker with a batch size above 1 on a tenant (UseRls) context, with the source and the
// join of the store README's "Tenancy and row security" section. Each step has one tenant, and each
// delivery a scope of its own that is initialized with a tenant and an actor.
public sealed class RlsContextWorkerTests(PostgreSqlFixture postgres)
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Failure = TimeSpan.FromMinutes(5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Deliveries_OfOneTenantInOneStep_AreHandledWithATenantAndAnActorEach()
    {
        await using var inbox = await TenantInbox.CreateAsync(postgres, Token);
        await inbox.AddDeliveryAsync("alpha", Token);
        await using var run = new Run(inbox, new TenantTurns("alpha", "beta"));

        Assert.Equal(Idle, await run.StartAsync());

        Assert.Empty(run.Logs.Alerts());
        var handled = run.Handled.ToArray();
        Assert.Equal(["alpha", "alpha", "beta"], handled.Select(call => call.Tenant.Value));
        Assert.Equal(3, handled.Select(call => call.Actor.Initiator).Distinct().Count());
        Assert.Equal(handled[0].Transaction, handled[1].Transaction);
        Assert.NotEqual(handled[0].Transaction, handled[2].Transaction);
        Assert.Equal(
            [new("alpha", true, 0, 1), new("alpha", true, 0, 1), new("beta", true, 0, 1)],
            await inbox.DeliveriesAsync(Token)
        );
        Assert.Equal(["alpha", "alpha", "beta"], await inbox.TenantsAsync("note", Token));
    }

    // Without a policy on the inbox table, a step also claims another tenant's delivery. The step
    // for alpha handles alpha's first, and the join refuses beta's.
    [Fact]
    public async Task Delivery_OfAnotherTenantThanItsStep_IsRefusedByTheJoinWithoutACharge()
    {
        await using var inbox = await TenantInbox.CreateAsync(postgres, Token);
        await inbox.AdministerAsync(
            """
            ALTER TABLE receiver.inbox DISABLE ROW LEVEL SECURITY;
            UPDATE receiver.inbox SET available_at = available_at - interval '1 hour'
            WHERE tenant_key = 'alpha';
            """,
            Token
        );
        await using var run = new Run(inbox, new TenantTurns("alpha"));

        Assert.Equal(Failure, await run.StartAsync());

        Assert.Equal("alpha", Assert.Single(run.Handled).Tenant.Value);
        Assert.IsType<InvalidOperationException>(Assert.Single(run.Logs.Alerts()).Exception);
        Assert.Equal(
            [new("alpha", false, 0, 0), new("beta", false, 0, 0)],
            await inbox.DeliveriesAsync(Token)
        );
        Assert.Empty(await inbox.TenantsAsync("note", Token));

        // Alone, the refused delivery takes no other with it.
        Assert.Equal(Failure, await run.ContinueAsync());

        Assert.Equal(
            [new("alpha", true, 0, 1), new("beta", false, 0, 0)],
            await inbox.DeliveriesAsync(Token)
        );
        Assert.Equal(["alpha"], await inbox.TenantsAsync("note", Token));
    }

    // The source of the README passes the check of the EF source on.
    [Fact]
    public async Task Worker_OverATenantContextWithARetryingStrategy_IsRefusedAtStartup()
    {
        await using var inbox = await TenantInbox.CreateAsync(postgres, Token);
        await using var run = new Run(inbox, new TenantTurns("alpha"), retries: true);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(run.StartAsync);

        Assert.Contains("EnableRetryOnFailure", refusal.Message);
    }

    // The worker on a clock that only the test advances. It stands still at its first pause.
    private sealed class Run : IAsyncDisposable
    {
        private readonly TimerSignallingTimeProvider _clock = new();
        private readonly ServiceProvider _provider;
        private readonly IHostedService _worker;

        internal Run(TenantInbox inbox, TenantTurns turns, bool retries = false)
        {
            var services = new ServiceCollection();
            Logs.Install(services);
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton(Handled);
            services.AddSingleton(turns);
            services.AddActorContext();
            services.AddTenantContext();
            services.AddPostgresTenantRls<TenantInboxDatabase>();
            services.AddDbContext<TenantInboxDatabase>(options =>
                options.UseNpgsql(inbox.Runtime, provider =>
                {
                    if (retries)
                        provider.EnableRetryOnFailure();
                })
            );
            services.AddPostgresInboxProcessor<TenantInboxDatabase>(
                TenantInbox.Inbox,
                TimeSpan.FromSeconds(30)
            );
            services.AddInboxHandler<TenantInboxDatabase, ActorNoteHandler>("render");
            services.AddScoped<IInboxTransactionSource<TenantInboxDatabase>, TenantStepSource>();
            services.AddScoped<IInboxTransactionJoin<TenantInboxDatabase>, TenantDeliveryJoin>();
            services.AddInboxWorker<TenantInboxDatabase>(
                "render",
                new() { IdleDelay = Idle, FailureDelay = Failure },
                batchSize: 10
            );
            _provider = services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
            );
            _worker = _provider.GetRequiredService<IHostedService>();
        }

        internal RecordingLogs Logs { get; } = new();

        internal ConcurrentQueue<HandledDelivery> Handled { get; } = [];

        internal async Task<TimeSpan> StartAsync()
        {
            await _worker.StartAsync(Token);
            return await PauseAsync();
        }

        internal Task<TimeSpan> ContinueAsync()
        {
            _clock.Advance(Failure);
            return PauseAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _worker
                .StopAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            await _provider.DisposeAsync();
        }

        private Task<TimeSpan> PauseAsync() =>
            _clock
                .TimerStartedAsync([Idle, Failure], Token)
                .WaitAsync(TimeSpan.FromSeconds(30), Token);
    }

    // Writes for the tenant that the join initialized, and initializes the actor itself.
    private sealed class ActorNoteHandler(
        TenantInboxDatabase database,
        ITenantContextAccessor tenancy,
        IActorContextInitializer actors,
        IActorContextAccessor actor,
        ConcurrentQueue<HandledDelivery> handled
    ) : EfInboxHandler<TenantInboxDatabase>(database)
    {
        protected override async Task HandleAsync(
            IncomingMessage message,
            DbTransaction transaction,
            CancellationToken cancellationToken
        )
        {
            actors.Initialize(
                new(
                    Actor.System(new ActorId("render-worker")),
                    Actor.Human(new ActorId($"user-{message.MessageId}"))
                )
            );
            var tenant = tenancy.Current.RequireTenant();
            Database.Add(new Note { Id = message.MessageId, TenantKey = tenant.Value });
            handled.Enqueue(
                new(
                    tenant,
                    actor.Current,
                    await Database
                        .Database.SqlQuery<string>(
                            $"""SELECT pg_current_xact_id()::text AS "Value" """
                        )
                        .SingleAsync(cancellationToken)
                )
            );
        }
    }
}
