using Gloaming.StorageVerification;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.StorageBehaviour;

// What a storage package's registration methods record, read back by the one call that verifies
// everything registered.
public abstract class RegisteredStorageBehaviour
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected abstract Task<RegisteredStorageHarness> HarnessAsync();

    [Fact]
    public async Task EveryRole_RegisteredUnderOneStoreKey_HasEachTableVerifiedByTheOneCall()
    {
        await using var harness = await HarnessAsync();
        await harness.ExecuteAsync(harness.CreateSql("sales"));
        var registrations = harness.Registrations<Sales>("sales");
        await using var services = Provider(registrations);

        Assert.Equal(
            Tables(registrations),
            await services.VerifyGloamingStorageAsync<Sales>(harness.Connection, Token)
        );
    }

    // The list of methods is compared with the package, so a new one that takes a table can't be
    // left out.
    [Fact]
    public async Task EachRegistrationMethodThatTakesATable_OnItsOwn_HasItsTablesVerified()
    {
        await using var harness = await HarnessAsync();
        await harness.ExecuteAsync(harness.CreateSql("sales"));
        var registrations = harness.Registrations<Sales>("sales");
        Assert.Equal(
            harness
                .Package.GetExportedTypes()
                .SelectMany(type => type.GetMethods())
                .Where(method =>
                    method.ReturnType == typeof(IServiceCollection)
                    && method
                        .GetParameters()
                        .Any(parameter => parameter.ParameterType == typeof(StorageTable))
                )
                .Select(method => method.Name)
                .Order(StringComparer.Ordinal),
            registrations.Select(registration => registration.Method).Order(StringComparer.Ordinal)
        );

        foreach (var registration in registrations)
        {
            await using var services = Provider([registration]);
            Assert.Equal(
                Tables([registration]),
                await services.VerifyGloamingStorageAsync<Sales>(harness.Connection, Token)
            );
        }
    }

    // Only the outbox and the inbox have the renamed column.
    [Fact]
    public async Task DifferencesInTwoTables_OfOneStoreKey_FailVerificationInOneException()
    {
        await using var harness = await HarnessAsync();
        await harness.ExecuteAsync(
            harness
                .CreateSql("sales")
                .Replace("last_failure_code", "failure_code", StringComparison.Ordinal)
        );
        var registrations = harness.Registrations<Sales>("sales");
        await using var services = Provider(registrations);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<Sales>(harness.Connection, Token)
        );

        string[] differences = failure.Message.Split('\n')[1..];
        Assert.Equal(differences.Distinct(), differences);
        Assert.Equal(
            Tables(registrations)
                .Where(table =>
                    table.StartsWith("inbox ", StringComparison.Ordinal)
                    || table.StartsWith("outbox ", StringComparison.Ordinal)
                ),
            Tables(registrations)
                .Where(table =>
                    differences.Any(difference =>
                        difference.Contains(
                            $"{table}: column last_failure_code ",
                            StringComparison.Ordinal
                        )
                    )
                )
        );
    }

    [Fact]
    public async Task TwoStoreKeys_VerifiedByOneOrTogether_CoverOnlyTheKeysAskedFor()
    {
        await using var harness = await HarnessAsync();
        await harness.ExecuteAsync(harness.CreateSql("sales"));
        var sales = harness.Registrations<Sales>("sales");
        var shipping = harness.Registrations<Shipping>("shipping");
        await using var services = Provider([.. sales, .. shipping]);

        // Shipping has no tables yet.
        Assert.Equal(
            Tables(sales),
            await services.VerifyGloamingStorageAsync<Sales>(harness.Connection, Token)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<Shipping>(harness.Connection, Token)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync(harness.Connection, Token)
        );

        await harness.ExecuteAsync(harness.CreateSql("shipping"));
        Assert.Equal(
            Tables(shipping),
            await services.VerifyGloamingStorageAsync<Shipping>(harness.Connection, Token)
        );
        Assert.Equal(
            Tables([.. sales, .. shipping]),
            await services.VerifyGloamingStorageAsync(harness.Connection, Token)
        );
    }

    // The driver doesn't know this transaction. Its tables outlive the refusal.
    [Fact]
    public async Task TransactionBegunAsText_OnTheConnectionOfTheOneCall_IsRejectedAndKeepsItsWork()
    {
        await using var harness = await HarnessAsync();
        await using var services = Provider(harness.Registrations<Sales>("sales"));
        await harness.ExecuteAsync(harness.BeginSql);
        await harness.ExecuteAsync(harness.CreateSql("sales"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<Sales>(harness.Connection, Token)
        );

        await harness.ExecuteAsync("COMMIT");
        await services.VerifyGloamingStorageAsync<Sales>(harness.Connection, Token);
    }

    private static ServiceProvider Provider(IReadOnlyList<StorageRegistration> registrations)
    {
        var services = new ServiceCollection();
        foreach (var registration in registrations)
            registration.Register(services);

        return services.BuildServiceProvider(validateScopes: true);
    }

    private static string[] Tables(IReadOnlyList<StorageRegistration> registrations) =>
        [
            .. registrations
                .SelectMany(registration => registration.Tables)
                .Distinct()
                .Order(StringComparer.Ordinal),
        ];

    private sealed class Sales;

    private sealed class Shipping;
}
