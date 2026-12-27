using System.Data.Common;
using Gloaming.StorageVerification;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.StorageBehaviour;

// What a storage package's registration methods record, read back by the one call that verifies
// everything registered.
public abstract class RegisteredStorageBehaviour(StorageRegistrations package)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // An open connection to a fresh database.
    protected abstract Task<DbConnection> OpenAsync();

    // Begins a transaction with SQL text, as a migration script does.
    protected virtual string BeginSql => "BEGIN";

    [Fact]
    public async Task EveryRole_RegisteredUnderOneStoreKey_HasEachTableVerifiedByTheOneCall()
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, package.CreateSql("sales"));
        var registrations = package.Calls<Sales>("sales");
        await using var services = Provider(registrations);

        Assert.Equal(
            Tables(registrations),
            await services.VerifyGloamingStorageAsync<Sales>(connection, Token)
        );
    }

    // The list of methods is compared with the package, so a new one that takes a table can't be
    // left out.
    [Fact]
    public async Task EachRegistrationMethodThatTakesATable_OnItsOwn_HasItsTablesVerified()
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, package.CreateSql("sales"));
        var registrations = package.Calls<Sales>("sales");
        Assert.Equal(
            package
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
                await services.VerifyGloamingStorageAsync<Sales>(connection, Token)
            );
        }
    }

    // A registration records its tables whatever else is recorded under the key.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EachRegistration_BesideAnotherFamily_HasItsTablesVerifiedInEitherOrder(
        bool otherFirst
    )
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, package.CreateSql("sales"));
        var other = new OtherStorage();
        var verified = new List<string>();
        var expected = new List<string>();

        foreach (var registration in package.Calls<Sales>("sales"))
        {
            var services = new ServiceCollection();
            if (otherFirst)
                services.AddKeyedSingleton<IStorageVerification>(typeof(Sales), other);

            registration.Register(services);
            if (!otherFirst)
                services.AddKeyedSingleton<IStorageVerification>(typeof(Sales), other);

            await using var provider = services.BuildServiceProvider(validateScopes: true);
            var names = await provider.VerifyGloamingStorageAsync<Sales>(connection, Token);
            verified.Add($"{registration.Method}: {string.Join(", ", names)}");
            string[] tables = [other.Name, .. Tables([registration])];
            expected.Add(
                $"{registration.Method}: {string.Join(", ", tables.Order(StringComparer.Ordinal))}"
            );
        }

        Assert.Equal(expected, verified);
    }

    // Only the outbox and the inbox have the renamed column.
    [Fact]
    public async Task DifferencesInTwoTables_OfOneStoreKey_FailVerificationInOneException()
    {
        await using var connection = await OpenAsync();
        await ExecuteAsync(
            connection,
            package
                .CreateSql("sales")
                .Replace("last_failure_code", "failure_code", StringComparison.Ordinal)
        );
        var registrations = package.Calls<Sales>("sales");
        await using var services = Provider(registrations);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<Sales>(connection, Token)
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
        await using var connection = await OpenAsync();
        await ExecuteAsync(connection, package.CreateSql("sales"));
        var sales = package.Calls<Sales>("sales");
        var shipping = package.Calls<Shipping>("shipping");
        await using var services = Provider([.. sales, .. shipping]);

        // Shipping has no tables yet.
        Assert.Equal(
            Tables(sales),
            await services.VerifyGloamingStorageAsync<Sales>(connection, Token)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<Shipping>(connection, Token)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync(connection, Token)
        );

        await ExecuteAsync(connection, package.CreateSql("shipping"));
        Assert.Equal(
            Tables(shipping),
            await services.VerifyGloamingStorageAsync<Shipping>(connection, Token)
        );
        Assert.Equal(
            Tables([.. sales, .. shipping]),
            await services.VerifyGloamingStorageAsync(connection, Token)
        );
    }

    // The driver doesn't know this transaction. Its tables outlive the refusal.
    [Fact]
    public async Task TransactionBegunAsText_OnTheConnectionOfTheOneCall_IsRejectedAndKeepsItsWork()
    {
        await using var connection = await OpenAsync();
        await using var services = Provider(package.Calls<Sales>("sales"));
        await ExecuteAsync(connection, BeginSql);
        await ExecuteAsync(connection, package.CreateSql("sales"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.VerifyGloamingStorageAsync<Sales>(connection, Token)
        );

        await ExecuteAsync(connection, "COMMIT");
        await services.VerifyGloamingStorageAsync<Sales>(connection, Token);
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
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

    // Another family's storage, of which this one knows nothing.
    private sealed class OtherStorage : IStorageVerification
    {
        public string Name => "another family's table";

        public Task<IReadOnlyList<string>> FindDifferencesAsync(
            DbConnection connection,
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
