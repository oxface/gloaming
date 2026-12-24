using System.Data.Common;
using System.Net;
using Gloaming.Samples.Wholesale.Api.Endpoints;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.Tests.Api;

// Protects: at most one catalog read per draft command, however many SKUs it names.
public sealed class CatalogReadTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CatalogRead_ForADraftWithFiftySkus_IsOneInventoryCommand()
    {
        var inventory = new CommandCounter();
        await using var app = await ApiHost.StartAsync(postgres, configureHost: builder =>
            builder.ConfigureServices(services =>
                services.ConfigureDbContext<InventoryDbContext>(options =>
                    options.AddInterceptors(inventory)
                )
            )
        );
        await app.ExecuteAsync(
            """
            INSERT INTO inventory.stock_availability (id, organization_key, sku, available_quantity)
            SELECT gen_random_uuid(), 'wholesale-alpha', 'SKU-' || number, 1
            FROM generate_series(1, 50) AS number
            """
        );
        using var client = app.SecureClient();
        var session = await app.IssueTokenAsync(client);
        inventory.Commands = 0;

        var created = await OrderLifecycleTests.CreateDraftAsync(
            client,
            session,
            OrderLifecycleTests.NewDraftRequest() with
            {
                Lines =
                [
                    .. Enumerable
                        .Range(1, 50)
                        .Select(number => new DraftOrderLine(
                            Guid.NewGuid(),
                            $"SKU-{number}",
                            1,
                            1
                        )),
                ],
            }
        );

        Assert.Equal(50, created.Lines.Count);
        Assert.Equal(1, inventory.Commands);

        // A change that adds no line names no SKU to look up.
        inventory.Commands = 0;
        using var edit = session.Request(
            HttpMethod.Put,
            $"{OrderLifecycleTests.DraftCollection()}/{created.Id}/lines",
            new DraftLinesEdit(created.Version, [], [], [created.Lines[0].Id])
        );
        using var edited = await client.SendAsync(edit, Token);
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        Assert.Equal(0, inventory.Commands);
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        internal int Commands;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref Commands);
            return ValueTask.FromResult(result);
        }
    }
}
