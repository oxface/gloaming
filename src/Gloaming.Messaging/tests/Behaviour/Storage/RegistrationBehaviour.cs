using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.StorageBehaviour;

// What the registration methods of a storage package do before any database exists: the rule for a
// repeated call, what they refuse, and how long what they add lives.
public abstract class RegistrationBehaviour(StorageRegistrations package)
{
    private static readonly StorageTable Outbox = new("billing", "outbox");

    // Every role is one service for its store. A second call, with the same table or with another
    // one, is refused as a repeat, names the store and adds nothing.
    [Fact]
    public void EachRegistration_RepeatedForOneStore_IsRefusedNamingTheStore()
    {
        var registrations = package.Calls<Billing>("first");
        var others = package.Calls<Billing>("second");
        Assert.NotEmpty(registrations);
        for (int index = 0; index < registrations.Count; index++)
        {
            var services = new ServiceCollection();
            registrations[index].Register(services);
            var registered = services.ToArray();

            foreach (var repeated in new[] { others[index], registrations[index] })
            {
                var refusal = Assert.Throws<InvalidOperationException>(() =>
                    repeated.Register(services)
                );
                AssertNamesTheRole(refusal, registered);
                Assert.Equal(registered, services);
            }
        }
    }

    // A refused dispatcher leaves out its publisher too.
    [Fact]
    public void Dispatcher_RepeatedWithAnotherPublisher_IsRefusedNamingTheStoreWithoutThePublisher()
    {
        var services = new ServiceCollection();
        package.AddDispatcher<Billing, IMessagePublisher>(services, Outbox, Options());
        var registered = services.ToArray();

        foreach (var table in new[] { new StorageTable("billing", "second"), Outbox })
        {
            var refusal = Assert.Throws<InvalidOperationException>(() =>
                package.AddDispatcher<Billing, RecordingPublisher>(services, table, Options())
            );
            AssertNamesTheRole(refusal, registered);
            Assert.Equal(registered, services);
        }
    }

    // Every role of a family against every other, in both orders. Were two tables admitted, one role
    // would write to a table that the others never read. The last pair reads alike with a period
    // between the names.
    [Theory]
    [InlineData("outbox")]
    [InlineData("inbox")]
    [InlineData("due-intent")]
    public void RolesOfOneStore_NamingDifferentTables_AreRefusedNamingTheStoreAndBothTables(
        string family
    )
    {
        foreach (
            var (table, other) in InBothOrders([
                .. package.DifferentTables,
                (new("billing", "messages"), new("archive", "messages")),
                (new("billing", "messages"), new("billing", "other")),
                (new("a.b", "c"), new("a", "b.c")),
            ])
        )
        {
            var firsts = Roles<Billing>(family, table);
            var others = Roles<Billing>(family, other);
            foreach (var (first, second) in Pairs(firsts, others))
            {
                var services = new ServiceCollection();
                first.Register(services);
                var registered = services.ToArray();

                var refusal = Assert.Throws<InvalidOperationException>(() =>
                    second.Register(services)
                );

                foreach (
                    string named in new[]
                    {
                        typeof(Billing).ToString(),
                        $"\"{table.Schema}\".\"{table.Name}\"",
                        $"\"{other.Schema}\".\"{other.Name}\"",
                    }
                )
                    Assert.Contains(named, refusal.Message, StringComparison.Ordinal);
                Assert.Equal(registered, services);
            }
        }
    }

    [Theory]
    [InlineData("outbox")]
    [InlineData("inbox")]
    [InlineData("due-intent")]
    public void RolesOfOneStore_NamingOneTable_AreRegistered(string family)
    {
        foreach (
            var (table, respelled) in InBothOrders([
                .. package.SpellingsOfOneTable,
                (new("billing", "messages"), new("billing", "messages")),
            ])
        )
        {
            var firsts = Roles<Billing>(family, table);
            var others = Roles<Billing>(family, respelled);
            foreach (var (first, second) in Pairs(firsts, others))
            {
                var services = new ServiceCollection();
                first.Register(services);
                second.Register(services);

                Assert.Equal(2, services.Count(item => item.ServiceType.IsGenericType));
            }
        }
    }

    [Theory]
    [InlineData("outbox")]
    [InlineData("inbox")]
    [InlineData("due-intent")]
    public void RolesOfTwoStores_NamingDifferentTables_AreRegistered(string family)
    {
        var firsts = Roles<Billing>(family, new("billing", family));
        var others = Roles<Shipping>(family, new("shipping", family));

        foreach (var (first, second) in Pairs(firsts, others))
        {
            var services = new ServiceCollection();
            first.Register(services);
            second.Register(services);

            Assert.Equal(2, services.Count(item => item.ServiceType.IsGenericType));
        }
    }

    // The other way round for a method that constructs its object first: a repeat whose table is
    // invalid too is refused for the table.
    [Fact]
    public void InboxProcessor_RegisteredAgainWithAnInvalidTable_IsRefusedForTheTable()
    {
        var services = new ServiceCollection();
        package.AddProcessor<Billing>(services, new("billing", "first"), TimeSpan.Zero);
        var registered = services.ToArray();

        foreach (var table in package.InvalidTables)
        {
            var refusal = Assert.ThrowsAny<ArgumentException>(() =>
                package.AddProcessor<Billing>(services, table!, TimeSpan.Zero)
            );
            Assert.Equal("table", refusal.ParamName);
            Assert.Equal(registered, services);
        }
    }

    [Fact]
    public void EachRegistration_OnItsOwn_AddsOneRoleAndNoWorker() =>
        Assert.All(package.Calls<Billing>("billing"), registration =>
        {
            var services = new ServiceCollection();
            registration.Register(services);

            Assert.Single(services, item => item.ServiceType.IsGenericType);
            Assert.DoesNotContain(services, item => item.ServiceType == typeof(IHostedService));
        });

    // No DbContext is registered, and the container checks that no scoped service leaves its scope.
    [Fact]
    public void EachRole_ResolvedInTwoScopes_IsOneServicePerScope()
    {
        var services = new ServiceCollection();
        foreach (var registration in package.Calls<Billing>("billing"))
            registration.Register(services);

        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        Assert.All(services.Where(item => item.ServiceType.IsGenericType), role =>
        {
            object resolved = first.ServiceProvider.GetRequiredService(role.ServiceType);
            Assert.Same(package.Package, resolved.GetType().Assembly);
            Assert.Same(resolved, first.ServiceProvider.GetRequiredService(role.ServiceType));
            Assert.NotSame(resolved, second.ServiceProvider.GetRequiredService(role.ServiceType));
        });
    }

    [Fact]
    public void ProcessorRetryDelay_Negative_IsRejectedOnRegistration()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentOutOfRangeException>("retryDelay", () =>
            package.AddProcessor<Billing>(services, new("billing", "inbox"), TimeSpan.FromTicks(-1))
        );

        Assert.Empty(services);
    }

    // The longest lease is 30 days.
    [Theory]
    [InlineData(0, false)]
    [InlineData(30 * TimeSpan.TicksPerDay, true)]
    [InlineData((30 * TimeSpan.TicksPerDay) + 1, false)]
    public void DispatcherRegistration_AtOrOutsideTheLeaseLimits_AddsOnlyWithAnAdmittedLease(
        long leaseTicks,
        bool admitted
    )
    {
        var services = new ServiceCollection();

        var failure = Record.Exception(() =>
            package.AddDispatcher<Billing, RecordingPublisher>(
                services,
                Outbox,
                new() { LeaseDuration = TimeSpan.FromTicks(leaseTicks) }
            )
        );

        Assert.Equal(admitted, failure is null);
        Assert.Equal(admitted, services.Count > 0);
        if (!admitted)
            Assert.Equal("options", Assert.IsType<ArgumentOutOfRangeException>(failure).ParamName);
    }

    // Every registration that takes the family's table: the store itself, its backlog and retention, the
    // outbox's and inbox's dead letters, their dispatcher or processor, and for the outbox the due
    // intents too, where the package has them. Every other table has a name of its own, so that only
    // the family's table differs.
    private StorageRegistration[] Roles<TStore>(string family, StorageTable table)
    {
        string named = family == "due-intent" ? "due" : family;
        StorageRegistration[] roles =
        [
            .. package
                .Calls<TStore>(role => role == named ? table : new("billing", $"other_{role}"))
                .Where(call => call.Tables.Contains($"{family} table {table}")),
        ];
        Assert.NotEmpty(roles);
        return roles;
    }

    private static IEnumerable<(StorageTable First, StorageTable Second)> InBothOrders(
        (StorageTable First, StorageTable Second)[] tables
    ) => tables.SelectMany(pair => new[] { pair, (pair.Second, pair.First) });

    private static IEnumerable<(StorageRegistration First, StorageRegistration Second)> Pairs(
        StorageRegistration[] firsts,
        StorageRegistration[] others
    ) =>
        from first in firsts
        from second in others
        where first.Method != second.Method
        select (first, second);

    private static OutboxDispatchOptions Options() =>
        new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero };

    // The refusal of a repeat names the role as a closed type, and with it the store, or the start
    // input and the state of a workflow. The refusal of another table names the store alone, so it
    // can't pass for this one.
    private static void AssertNamesTheRole(
        InvalidOperationException refusal,
        IEnumerable<ServiceDescriptor> registered
    ) =>
        Assert.Contains(
            Assert
                .Single(registered, item => item.ServiceType.IsGenericType)
                .ServiceType.ToString(),
            refusal.Message,
            StringComparison.Ordinal
        );

    private sealed class Billing;

    private sealed class Shipping;
}
