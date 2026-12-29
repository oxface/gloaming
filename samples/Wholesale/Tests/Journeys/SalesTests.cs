using System.Net.Http.Json;
using Gloaming.Samples.Wholesale.Api.Endpoints;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Tests.Api;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Samples.Wholesale.Tests.Journeys;

// Composes: the Api on its restricted logins, Tenancy, CommandReceipts and EventReactions.
// Protects: a member can take an order from draft to submission within the customer's allowance.
public sealed class SalesTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task DraftOrder_ChangedAndSubmitted_ReservesItsTotalFromTheAllowance()
    {
        var token = TestContext.Current.CancellationToken;
        await using var app = await ApiHost.StartAsync(postgres);
        await app.StageAllowanceAsync(ceiling: 50);
        using var client = app.SecureClient();
        var session = await app.IssueTokenAsync(client);

        // One line of 20.
        var draft = await OrderLifecycleTests.CreateDraftAsync(
            client,
            session,
            OrderLifecycleTests.NewDraftRequest()
        );
        Assert.Equal(20, draft.Total);

        // A second line brings the total to 40.
        var line = new DraftOrderLine(Guid.NewGuid(), "DEMO-NOTEBOOK", 1, 20);
        var edit = new DraftLinesEdit(draft.Version, [line], [], []);
        var changed = await SendAsync(HttpMethod.Put, "lines", edit);
        Assert.Equal(40, changed.Total);

        // Submission commits the order and reserves its total together.
        await SendAsync(HttpMethod.Post, "submit", new SubmitDraft(changed.Version));
        using var read = app.Request(DraftPath(), "https://identity.test");
        using var answer = await client.SendAsync(read, token);
        var stored = await answer.Content.ReadFromJsonAsync<DraftOrder>(token);
        Assert.True(stored!.IsSubmitted);
        const string reserved =
            "SELECT count(*) FROM sales.customer_order_allowances WHERE reserved = 40";
        Assert.Equal(1, await Sql.CountAsync(app.Owner, reserved, token));

        string DraftPath() => $"{OrderLifecycleTests.DraftCollection()}/{draft.Id:D}";

        async Task<DraftOrder> SendAsync<T>(HttpMethod method, string action, T body)
        {
            using var request = session.Request(method, $"{DraftPath()}/{action}", body);
            using var response = await client.SendAsync(request, token);
            response.EnsureSuccessStatusCode();

            return (await response.Content.ReadFromJsonAsync<DraftOrder>(token))!;
        }
    }
}
