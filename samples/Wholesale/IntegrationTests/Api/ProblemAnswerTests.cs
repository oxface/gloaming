using System.Net;
using System.Net.Http.Json;
using Gloaming.Samples.Wholesale.Api.Endpoints;
using Gloaming.Samples.Wholesale.Sales;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

// Protects: the status and the problem body of the HTTP host's refusals.
public sealed partial class CompositionTests
{
    [Fact]
    public async Task Refusal_FromABusinessEndpoint_IsAProblemWithItsStatus()
    {
        await using var app = await StartAsync();
        using var client = SecureClient(app);
        var session = await IssueTokenAsync(app, client);
        string draft = $"{DraftCollection()}/{DraftOrderAccessDemoSeed.OrderId:D}";
        string missing = $"{DraftCollection()}/{Guid.NewGuid():D}";
        string membership = "/organizations/north-supply/memberships/";

        foreach (
            var (status, path) in new[]
            {
                (400, DraftCollection() + "?limit=101"),
                (400, DraftCollection() + "?offset=-1"),
                (400, DraftCollection() + "?currency=%20"),
                (400, membership + Guid.Empty),
                (404, membership + Guid.NewGuid()),
                (404, missing),
                (404, "/organizations/north-supply/customers/" + Guid.NewGuid() + "/profile"),
            }
        )
        {
            using var request = Request(app, path, "https://identity.test");
            using var response = await client.SendAsync(request, Token);
            await AssertProblemAsync(status, response);
        }

        // Invalid input that only Sales can judge: the draft's own rules and its stored lines.
        foreach (
            var (status, method, path, body) in new (int, HttpMethod, string, object)[]
            {
                (400, HttpMethod.Post, DraftCollection(), NewDraftRequest() with { Lines = [] }),
                (400, HttpMethod.Post, DraftCollection(), NewDraftRequest() with { Lines = null! }),
                (400, HttpMethod.Put, draft + "/lines", new DraftLinesEdit(1, [], [], [])),
                (
                    400,
                    HttpMethod.Put,
                    draft + "/lines",
                    new DraftLinesEdit(1, [], [], [Guid.NewGuid()])
                ),
                (
                    409,
                    HttpMethod.Put,
                    draft + "/lines",
                    new DraftLinesEdit(9, [], [], [DraftOrderAccessDemoSeed.LineId])
                ),
                (404, HttpMethod.Post, missing + "/submit", new SubmitDraft(1)),
            }
        )
        {
            using var request = ProductOrderRequest(session, method, path, body);
            using var response = await client.SendAsync(request, Token);
            await AssertProblemAsync(status, response);
        }

        static async Task AssertProblemAsync(int status, HttpResponseMessage response)
        {
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Equal(
                "application/problem+json",
                response.Content.Headers.ContentType?.MediaType
            );
        }
    }
}
