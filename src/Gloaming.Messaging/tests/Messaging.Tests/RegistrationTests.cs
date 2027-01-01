using Gloaming.Messaging.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.Tests;

// The registration methods that need no database package.
public sealed class RegistrationTests
{
    private const string Subscription = "billing";

    private static readonly TimeSpan Month = TimeSpan.FromDays(30);

    [Fact]
    public void HandlerPolicyOrList_RegisteredTwiceForOneStore_IsRefusedNamingTheStore()
    {
        (Action<IServiceCollection> First, Action<IServiceCollection> Second)[] registrations =
        [
            (
                services => services.AddInboxHandler<Billing, Handler>(Subscription),
                services => services.AddInboxHandler<Billing, OtherHandler>(Subscription)
            ),
            (
                services => services.AddInboxFailurePolicy<Billing, InboxPolicy>(),
                services => services.AddInboxFailurePolicy<Billing, OtherInboxPolicy>()
            ),
            (
                services => services.AddOutboxFailurePolicy<Billing, OutboxPolicy>(),
                services => services.AddOutboxFailurePolicy<Billing, OtherOutboxPolicy>()
            ),
            (
                services => services.AddDueIntentScopes<Billing>(["reminders"]),
                services => services.AddDueIntentScopes<Billing>(["renewals"])
            ),
            (
                services => services.AddRecurringGenerations<Billing>([]),
                services => services.AddRecurringGenerations<Billing>([])
            ),
            (
                services => services.AddOutboxRetentionRoutes<Billing>([new("render", Month)]),
                services => services.AddOutboxRetentionRoutes<Billing>([])
            ),
            (
                services =>
                    services.AddInboxRetentionLanes<Billing>([new(Subscription, "orders", Month)]),
                services => services.AddInboxRetentionLanes<Billing>([])
            ),
            (
                services =>
                    services.AddDueIntentRetentionScopes<Billing>([new("reminders", Month)]),
                services => services.AddDueIntentRetentionScopes<Billing>([])
            ),
        ];
        foreach (var (first, second) in registrations)
        {
            var services = new ServiceCollection();
            first(services);
            var registered = Assert.Single(services);

            foreach (var repeated in new[] { second, first })
            {
                var refusal = Assert.Throws<InvalidOperationException>(() => repeated(services));
                Assert.Contains(typeof(Billing).FullName!, refusal.Message);
                Assert.Same(registered, Assert.Single(services));
            }
        }
    }

    // Storage packages supply the comparer. Without one, neither the first table nor a later one is
    // compared or recorded.
    [Fact]
    public void TableOfAStore_WithoutANameComparer_IsRefusedAndNotRecorded()
    {
        StorageTable table = new("billing", "messages");
        var empty = new ServiceCollection();
        var populated = new ServiceCollection();
        MessagingStorageRules.BindOutboxTable<Billing>(populated, table, StringComparer.Ordinal);
        MessagingStorageRules.BindInboxTable<Billing>(populated, table, StringComparer.Ordinal);
        MessagingStorageRules.BindDueIntentTable<Billing>(populated, table, StringComparer.Ordinal);

        foreach (var services in new[] { empty, populated })
        {
            var registered = services.ToArray();

            Assert.Throws<ArgumentNullException>("nameComparer", () =>
                MessagingStorageRules.BindOutboxTable<Billing>(services, table, null!)
            );
            Assert.Throws<ArgumentNullException>("nameComparer", () =>
                MessagingStorageRules.BindInboxTable<Billing>(services, table, null!)
            );
            Assert.Throws<ArgumentNullException>("nameComparer", () =>
                MessagingStorageRules.BindDueIntentTable<Billing>(services, table, null!)
            );
            Assert.Equal(registered, services);
        }
    }

    // Quoted without doubling the quotes in them, both would read "a"."b"."c".
    [Fact]
    public void TableOfAStore_WithQuotesInItsNames_IsToldApartInTheRefusal()
    {
        var services = new ServiceCollection();
        MessagingStorageRules.BindOutboxTable<Billing>(
            services,
            new("a\".\"b", "c"),
            StringComparer.Ordinal
        );

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            MessagingStorageRules.BindOutboxTable<Billing>(
                services,
                new("a", "b\".\"c"),
                StringComparer.Ordinal
            )
        );

        Assert.Contains("\"a\"\".\"\"b\".\"c\"", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("\"a\".\"b\"\".\"\"c\"", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FailurePolicies_ResolvedInTwoScopes_AreOnePerScope()
    {
        using var provider = new ServiceCollection()
            .AddInboxFailurePolicy<Billing, InboxPolicy>()
            .AddOutboxFailurePolicy<Billing, OutboxPolicy>()
            .BuildServiceProvider(validateScopes: true);
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();

        foreach (
            var policy in new[]
            {
                typeof(IInboxFailurePolicy<Billing>),
                typeof(IOutboxFailurePolicy<Billing>),
            }
        )
        {
            object resolved = first.ServiceProvider.GetRequiredService(policy);
            Assert.Same(resolved, first.ServiceProvider.GetRequiredService(policy));
            Assert.NotSame(resolved, second.ServiceProvider.GetRequiredService(policy));
        }
    }

    [Fact]
    public void Handler_ForAnotherSubscriptionOfTheStore_IsRegisteredBesideTheFirst()
    {
        var services = new ServiceCollection();

        services.AddInboxHandler<Billing, Handler>(Subscription);
        services.AddInboxHandler<Billing, OtherHandler>("shipping");

        Assert.Equal([Subscription, "shipping"], services.Select(item => item.ServiceKey));
    }

    // A worker is a polling loop, not a service bound to the store: no call is lost.
    [Fact]
    public void Worker_RegisteredTwiceForOneStore_IsAddedBesideTheFirst()
    {
        var polling = new WorkerPollingOptions
        {
            IdleDelay = TimeSpan.FromSeconds(1),
            FailureDelay = TimeSpan.FromSeconds(1),
        };
        var services = new ServiceCollection();

        services.AddOutboxWorker<Billing>(polling).AddOutboxWorker<Billing>(polling);
        services
            .AddInboxWorker<Billing>(Subscription, polling)
            .AddInboxWorker<Billing>(Subscription, polling);
        services.AddDueIntentWorker<Billing>(polling).AddDueIntentWorker<Billing>(polling);
        services
            .AddRecurringIntentWorker<Billing>(polling)
            .AddRecurringIntentWorker<Billing>(polling);
        var hourly = new WorkerPollingOptions { IdleDelay = TimeSpan.FromHours(1) };
        services
            .AddOutboxRetentionWorker<Billing>(hourly)
            .AddOutboxRetentionWorker<Billing>(hourly);
        services.AddInboxRetentionWorker<Billing>(hourly).AddInboxRetentionWorker<Billing>(hourly);
        services
            .AddDueIntentRetentionWorker<Billing>(hourly)
            .AddDueIntentRetentionWorker<Billing>(hourly);

        Assert.Equal(14, services.Count);
    }

    // Every worker takes the one options record and applies the same bounds.
    [Theory]
    [InlineData(0, 1, false)]
    [InlineData(-1, 1, false)]
    [InlineData(int.MaxValue + 1L, 1, false)]
    [InlineData(1, 0, false)]
    [InlineData(1, -1, false)]
    [InlineData(1, int.MaxValue + 1L, false)]
    [InlineData(1, 1, true)]
    [InlineData(int.MaxValue, int.MaxValue, true)]
    public void WorkerPollingDelay_OnRegistration_IsAdmittedOnlyIfPositiveAndWithinTaskDelayBounds(
        long idleMilliseconds,
        long failureMilliseconds,
        bool admitted
    )
    {
        var options = new WorkerPollingOptions
        {
            IdleDelay = TimeSpan.FromMilliseconds(idleMilliseconds),
            FailureDelay = TimeSpan.FromMilliseconds(failureMilliseconds),
        };
        Action<IServiceCollection>[] registrations =
        [
            services => services.AddOutboxWorker<Billing>(options),
            services => services.AddInboxWorker<Billing>("render", options),
            services => services.AddDueIntentWorker<Billing>(options),
            services => services.AddRecurringIntentWorker<Billing>(options),
        ];

        foreach (var register in registrations)
        {
            var services = new ServiceCollection();
            if (!admitted)
            {
                var error = Assert.Throws<ArgumentOutOfRangeException>(() => register(services));
                Assert.Equal("options", error.ParamName);
                Assert.Contains(
                    idleMilliseconds == 1
                        ? nameof(options.FailureDelay)
                        : nameof(options.IdleDelay),
                    error.Message
                );
                Assert.Empty(services);
                continue;
            }

            register(services);
            Assert.Equal(typeof(IHostedService), Assert.Single(services).ServiceType);
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1001, false)]
    [InlineData(1, true)]
    [InlineData(1000, true)]
    public void OutboxBatchSize_OnRegistration_IsAdmittedOnlyFromOneThroughOneThousand(
        int batchSize,
        bool admitted
    )
    {
        var services = new ServiceCollection();

        if (!admitted)
        {
            Assert.Throws<ArgumentOutOfRangeException>(nameof(batchSize), () =>
                services.AddOutboxWorker<Billing>(new(), batchSize)
            );
            Assert.Empty(services);
            return;
        }

        services.AddOutboxWorker<Billing>(new(), batchSize);
        Assert.Equal(typeof(IHostedService), Assert.Single(services).ServiceType);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(101, false)]
    [InlineData(1, true)]
    [InlineData(100, true)]
    public void InboxBatchSize_OnRegistration_IsAdmittedOnlyFromOneThroughOneHundred(
        int batchSize,
        bool admitted
    )
    {
        var services = new ServiceCollection();

        if (!admitted)
        {
            Assert.Throws<ArgumentOutOfRangeException>(nameof(batchSize), () =>
                services.AddInboxWorker<Billing>(Subscription, new(), batchSize)
            );
            Assert.Empty(services);
            return;
        }

        services.AddInboxWorker<Billing>(Subscription, new(), batchSize);
        Assert.Equal(typeof(IHostedService), Assert.Single(services).ServiceType);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(int.MaxValue, true)]
    public void DueIntentBatchSize_OnRegistration_IsAdmittedOnlyFromOne(
        int batchSize,
        bool admitted
    )
    {
        var services = new ServiceCollection();

        if (!admitted)
        {
            Assert.Throws<ArgumentOutOfRangeException>(nameof(batchSize), () =>
                services.AddDueIntentWorker<Billing>(new(), batchSize)
            );
            Assert.Empty(services);
            return;
        }

        services.AddDueIntentWorker<Billing>(new(), batchSize);
        Assert.Equal(typeof(IHostedService), Assert.Single(services).ServiceType);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(int.MaxValue, true)]
    public void RecurringMaxExamined_OnRegistration_IsAdmittedOnlyFromOne(
        int maxExamined,
        bool admitted
    )
    {
        var services = new ServiceCollection();

        if (!admitted)
        {
            Assert.Throws<ArgumentOutOfRangeException>(nameof(maxExamined), () =>
                services.AddRecurringIntentWorker<Billing>(new(), maxExamined)
            );
            Assert.Empty(services);
            return;
        }

        services.AddRecurringIntentWorker<Billing>(new(), maxExamined);
        Assert.Equal(typeof(IHostedService), Assert.Single(services).ServiceType);
    }

    // The default of 100 milliseconds suits the workers that deliver messages. Here it is refused, so
    // that no host gets it by leaving the delay out or by sharing the options of another worker.
    [Theory]
    [InlineData(null, 1000, false)]
    [InlineData(59_999L, 1000, false)]
    [InlineData(int.MaxValue + 1L, 1000, false)]
    [InlineData(60_000L, 0, false)]
    [InlineData(60_000L, 1, true)]
    [InlineData((long)int.MaxValue, 1, true)]
    public void RetentionPollingDelay_OnRegistration_IsAdmittedOnlyFromAMinuteOfIdleDelay(
        long? idleMilliseconds,
        long failureMilliseconds,
        bool admitted
    )
    {
        var options = new WorkerPollingOptions
        {
            FailureDelay = TimeSpan.FromMilliseconds(failureMilliseconds),
        };
        if (idleMilliseconds is { } idle)
            options = options with { IdleDelay = TimeSpan.FromMilliseconds(idle) };

        foreach (var register in RetentionWorkers)
            AssertAdmission("options", admitted, services => register(services, options, 1));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1001, false)]
    [InlineData(1, true)]
    [InlineData(1000, true)]
    public void RetentionBatchSize_OnRegistration_IsAdmittedOnlyFromOneThroughOneThousand(
        int batchSize,
        bool admitted
    )
    {
        var hourly = new WorkerPollingOptions { IdleDelay = TimeSpan.FromHours(1) };

        foreach (var register in RetentionWorkers)
            AssertAdmission("batchSize", admitted, services =>
                register(services, hourly, batchSize)
            );
    }

    // Its cutoff would be the present or later, and every finished row older than that.
    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    public void RetentionPeriod_ThatIsNotPositive_IsRejected(long ticks)
    {
        var period = TimeSpan.FromTicks(ticks);

        Assert.Throws<ArgumentOutOfRangeException>("period", () =>
            new OutboxRetentionRoute("render", period)
        );
        Assert.Throws<ArgumentOutOfRangeException>("period", () =>
            new InboxRetentionLane(Subscription, "orders", period)
        );
        Assert.Throws<ArgumentOutOfRangeException>("period", () =>
            new DueIntentRetentionScope("reminders", period)
        );
    }

    // The deletion would refuse the same key in every round.
    [Fact]
    public void RetentionKey_OutsideTheKeyRule_IsRejected()
    {
        Assert.Throws<ArgumentException>("routeKey", () => new OutboxRetentionRoute("a ", Month));
        Assert.Throws<ArgumentException>("subscriptionKey", () =>
            new InboxRetentionLane("a ", "orders", Month)
        );
        Assert.Throws<ArgumentException>("producerKey", () =>
            new InboxRetentionLane(Subscription, "a ", Month)
        );
        Assert.Throws<ArgumentException>("scopeKey", () =>
            new DueIntentRetentionScope("a ", Month)
        );
    }

    [Fact]
    public void NullRetentionEntry_InAFixedList_IsRejectedWithoutARegistration()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>("routes", () =>
            services.AddOutboxRetentionRoutes<Billing>([null!])
        );
        Assert.Throws<ArgumentException>("lanes", () =>
            services.AddInboxRetentionLanes<Billing>([null!])
        );
        Assert.Throws<ArgumentException>("scopes", () =>
            services.AddDueIntentRetentionScopes<Billing>([null!])
        );

        Assert.Empty(services);
    }

    // A listing with it would fail in every round.
    [Fact]
    public void NullGeneration_InAFixedList_IsRejectedWithoutARegistration()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>("generations", () =>
            services.AddRecurringGenerations<Billing>([null!])
        );

        Assert.Empty(services);
    }

    // A release would refuse the same key in every round.
    [Theory]
    [InlineData("reminders ")]
    [InlineData("")]
    [InlineData(null)]
    public void ScopeKey_OutsideTheKeyRule_IsRejectedWithoutARegistration(string? scopeKey)
    {
        var services = new ServiceCollection();

        Assert.ThrowsAny<ArgumentException>(() =>
            services.AddDueIntentScopes<Billing>(["reminders", scopeKey!])
        );

        Assert.Empty(services);
    }

    // The processor would refuse the same key on every attempt.
    [Fact]
    public void SubscriptionKey_OutsideTheKeyRule_IsRejectedForAWorkerAndAHandler()
    {
        var polling = new WorkerPollingOptions
        {
            IdleDelay = TimeSpan.FromSeconds(1),
            FailureDelay = TimeSpan.FromSeconds(1),
        };
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>("subscriptionKey", () =>
            services.AddInboxWorker<Billing>("billing ", polling)
        );
        Assert.Throws<ArgumentException>("subscriptionKey", () =>
            services.AddInboxHandler<Billing, Handler>("billing ")
        );
        Assert.Throws<ArgumentException>("subscriptionKey", () =>
            services.AddInboxWorker<Billing>("billing\t", polling)
        );
        Assert.Empty(services);
    }

    private static Action<IServiceCollection, WorkerPollingOptions, int>[] RetentionWorkers =>
        [
            (services, options, size) => services.AddOutboxRetentionWorker<Billing>(options, size),
            (services, options, size) => services.AddInboxRetentionWorker<Billing>(options, size),
            (services, options, size) =>
                services.AddDueIntentRetentionWorker<Billing>(options, size),
        ];

    // One worker is registered, or the argument is refused and nothing is.
    private static void AssertAdmission(
        string argument,
        bool admitted,
        Action<IServiceCollection> register
    )
    {
        var services = new ServiceCollection();
        if (!admitted)
        {
            Assert.Throws<ArgumentOutOfRangeException>(argument, () => register(services));
            Assert.Empty(services);
            return;
        }

        register(services);
        Assert.Equal(typeof(IHostedService), Assert.Single(services).ServiceType);
    }

    private sealed class Billing;

    private class Handler : IInboxHandler<Billing>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class OtherHandler : Handler;

    private class InboxPolicy : IInboxFailurePolicy<Billing>
    {
        public FailureDecision Decide(InboxFailure failure) => throw new NotSupportedException();
    }

    private sealed class OtherInboxPolicy : InboxPolicy;

    private class OutboxPolicy : IOutboxFailurePolicy<Billing>
    {
        public FailureDecision Decide(OutboxFailure failure) => throw new NotSupportedException();
    }

    private sealed class OtherOutboxPolicy : OutboxPolicy;
}
