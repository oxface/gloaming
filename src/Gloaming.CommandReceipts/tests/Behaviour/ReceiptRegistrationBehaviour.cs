using System.Data.Common;
using Gloaming.StorageVerification;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.CommandReceipts.Behaviour;

/// <summary>What every database package's registration method adds for one store key: the store that
/// a handler injects, and the table that the one verification call reads back.</summary>
public abstract class ReceiptRegistrationBehaviour(ReceiptHarness harness) : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <inheritdoc />
    public async ValueTask InitializeAsync() => await harness.CreateDatabaseAsync(Token);

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return harness.DisposeAsync();
    }

    [Fact]
    public async Task Store_InjectedByItsStoreKey_RetainsInTheTableOfThatKey()
    {
        var services = new ServiceCollection();
        harness.Register<Sales>(services, harness.TableName);
        harness.Register<Shipping>(services, "shipping_results");
        services.AddScoped<SalesHandler>();
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var shipping = provider.GetRequiredKeyedService<CommandReceiptStore>(typeof(Shipping));
        await using var connection = await harness.OpenAsync(Token);
        await ExecuteAsync(connection, shipping.CreateTableSql());
        await using var scope = provider.CreateAsyncScope();
        var sales = scope.ServiceProvider.GetRequiredService<SalesHandler>().Receipts;
        var key = new CommandReceiptKey("tenant-a", "publish", Guid.NewGuid());
        await using var transaction = await harness.BeginAsync(connection, Token);

        Assert.Null(await sales.AcquireAsync(transaction, key, "input", Token));
        await sales.RetainAsync(transaction, key, "input", new(1, "sold"), Token);

        Assert.Equal(
            new CommandReceiptContent(1, "sold"),
            await harness.Receipts.AcquireAsync(transaction, key, "input", Token)
        );
        Assert.Null(await shipping.AcquireAsync(transaction, key, "input", Token));
    }

    [Fact]
    public async Task Input_OverTheRegisteredBudget_IsRejected()
    {
        var services = new ServiceCollection();
        harness.Register<Sales>(services, harness.TableName, maxTextBytes: 4);
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var receipts = provider.GetRequiredKeyedService<CommandReceiptStore>(typeof(Sales));
        await using var connection = await harness.OpenAsync(Token);
        await using var transaction = await harness.BeginAsync(connection, Token);
        var key = new CommandReceiptKey("tenant-a", "publish", Guid.NewGuid());

        await Assert.ThrowsAsync<ArgumentException>("input", () =>
            receipts.AcquireAsync(transaction, key, "12345", Token)
        );
        Assert.Null(await receipts.AcquireAsync(transaction, key, "1234", Token));
    }

    // A dropped second call would hide a mistake such as a wrong table name.
    [Fact]
    public void Registration_RepeatedForOneStoreKey_IsRejectedNamingTheKey()
    {
        var services = new ServiceCollection();
        harness.Register<Sales>(services, harness.TableName);
        harness.Register<Shipping>(services, "shipping_results");
        var registered = services.ToArray();

        var failure = Assert.Throws<InvalidOperationException>(() =>
            harness.Register<Sales>(services, "other_results")
        );

        Assert.Contains(typeof(Sales).ToString(), failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(CommandReceiptStore), failure.Message, StringComparison.Ordinal);
        Assert.Equal(registered, services);
    }

    [Fact]
    public void TableName_ThatIsBlank_IsRejectedOnRegistration()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>("table", () => harness.Register<Sales>(services, " "));
        Assert.Empty(services);
    }

    [Fact]
    public void Budget_ThatIsNotPositive_IsRejectedOnRegistration()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentOutOfRangeException>("maxTextBytes", () =>
            harness.Register<Sales>(services, harness.TableName, maxTextBytes: 0)
        );
        Assert.Empty(services);
    }

    [Fact]
    public async Task RegisteredTable_ByTheOneCall_IsVerifiedUnderItsStoreKey()
    {
        var services = new ServiceCollection();
        harness.Register<Sales>(services, harness.TableName);
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var connection = await harness.OpenAsync(Token);

        Assert.Equal(
            [harness.VerifiedName],
            await provider.VerifyGloamingStorageAsync<Sales>(connection, Token)
        );

        await ExecuteAsync(connection, $"DROP TABLE {harness.ReceiptTable}");
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.VerifyGloamingStorageAsync<Sales>(connection, Token)
        );
        Assert.Contains(harness.VerifiedName, failure.Message, StringComparison.Ordinal);
    }

    // The registration records its table whatever else is recorded under the key.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RegisteredTable_BesideAnotherFamily_IsVerifiedInEitherOrder(bool otherFirst)
    {
        var other = new OtherStorage();
        var services = new ServiceCollection();
        if (otherFirst)
            services.AddKeyedSingleton<IStorageVerification>(typeof(Sales), other);

        harness.Register<Sales>(services, harness.TableName);
        if (!otherFirst)
            services.AddKeyedSingleton<IStorageVerification>(typeof(Sales), other);

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var connection = await harness.OpenAsync(Token);

        Assert.Equal(
            new[] { other.Name, harness.VerifiedName }.Order(StringComparer.Ordinal),
            await provider.VerifyGloamingStorageAsync<Sales>(connection, Token)
        );
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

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

    // As an application's handler takes its module's store.
    private sealed class SalesHandler(
        [FromKeyedServices(typeof(Sales))] CommandReceiptStore receipts
    )
    {
        public CommandReceiptStore Receipts { get; } = receipts;
    }
}
