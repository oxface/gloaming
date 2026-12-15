using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Api.Endpoints;
using Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Local;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

// Composes: ActorIdentity, Tenancy, CommandReceipts and EventReactions.
// Protects: the draft lifecycle and allowance reservation.
public sealed partial class CompositionTests
{
    [Fact]
    public async Task ProductApiCreatesChangesAndSubmitsWithRequiredAllowanceRollback()
    {
        await using var app = await StartAsync();
        await using (var setup = AdministrationScope(app, "application-alpha"))
        {
            var database = setup.ServiceProvider.GetRequiredService<SalesDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            SalesDemoSeed.StageOrderAllowance(database, 50);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        using var client = SecureClient(app);
        var session = await IssueTokenAsync(app, client);
        var line = Guid.NewGuid();
        var added = Guid.NewGuid();
        var path = DraftCollection();
        var create = NewDraftRequest() with { Lines = [new(line, "DEMO-NOTEBOOK", 2, 20)] };
        using (var unprotected = Request(app, path, "https://identity.test"))
        {
            unprotected.Method = HttpMethod.Post;
            unprotected.Content = JsonContent.Create(create);
            using var rejected = await client.SendAsync(unprotected, Token);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }

        DraftOrder created;
        using (var request = ProductOrderRequest(session, HttpMethod.Post, path, create))
        using (var response = await client.SendAsync(request, Token))
        {
            response.EnsureSuccessStatusCode();
            created = (await response.Content.ReadFromJsonAsync<DraftOrder>(Token))!;
            Assert.Equal(1, created.Version);
            Assert.NotEqual(Guid.Empty, created.Id);
            Assert.NotEqual(create.OperationId, created.Id);
            Assert.False(string.IsNullOrWhiteSpace(created.Code));
        }

        path += "/" + created.Id.ToString("D");
        using (
            var request = ProductOrderRequest(
                session,
                HttpMethod.Put,
                path + "/lines",
                new DraftLinesEdit(1, [new(added, "DEMO-NOTEBOOK", 1, 20)], [], [])
            )
        )
        using (var response = await client.SendAsync(request, Token))
        {
            response.EnsureSuccessStatusCode();
            Assert.Equal(60, (await response.Content.ReadFromJsonAsync<DraftOrder>(Token))!.Total);
        }

        var replay = await CreateDraftAsync(client, session, create);
        Assert.Equal(created.Id, replay.Id);
        Assert.Equal(created.Version, replay.Version);
        Assert.Equal(created.Total, replay.Total);

        using (
            var request = ProductOrderRequest(
                session,
                HttpMethod.Post,
                path + "/submit",
                new SubmitDraft(2)
            )
        )
        using (var response = await client.SendAsync(request, Token))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        using (var read = Request(app, path, "https://identity.test"))
        using (var response = await client.SendAsync(read, Token))
        {
            var unchanged = await response.Content.ReadFromJsonAsync<DraftOrder>(Token);
            Assert.False(unchanged!.IsSubmitted);
            Assert.Equal(2, unchanged.Version);
        }

        using (
            var request = ProductOrderRequest(
                session,
                HttpMethod.Put,
                path + "/lines",
                new DraftLinesEdit(2, [], [], [added])
            )
        )
        using (var response = await client.SendAsync(request, Token))
            response.EnsureSuccessStatusCode();

        Guid submissionId = Guid.NewGuid();
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using (
                var request = ProductOrderRequest(
                    session,
                    HttpMethod.Post,
                    path + "/submit",
                    new SubmitDraft(3, submissionId)
                )
            )
            using (var response = await client.SendAsync(request, Token))
            {
                response.EnsureSuccessStatusCode();
                var submitted = await response.Content.ReadFromJsonAsync<DraftOrder>(Token);
                Assert.True(submitted!.IsSubmitted);
                Assert.Equal(4, submitted.Version);
            }
        }

        using (
            var request = ProductOrderRequest(
                session,
                HttpMethod.Post,
                path + "/submit",
                new SubmitDraft(4, submissionId)
            )
        )
        using (var response = await client.SendAsync(request, Token))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        await using var observer = AdministrationScope(app, "application-alpha");
        var databaseAfter = observer.ServiceProvider.GetRequiredService<SalesDbContext>();
        Assert.Equal(
            40,
            await databaseAfter
                .Database.SqlQueryRaw<decimal>(
                    "SELECT reserved AS \"Value\" FROM sales.customer_order_allowances WHERE organization_key = 'wholesale-alpha'"
                )
                .SingleAsync(Token)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentDraftCreateWaitsForCommitOrRollback(bool rollback)
    {
        await using var app = await StartAsync();
        using var client = SecureClient(app);
        var session = await IssueTokenAsync(app, client);
        var create = NewDraftRequest();
        string connection = app.Configuration.GetConnectionString("Access")!;
        Guid stagedId;
        Task<DraftOrder> retry;
        await using (var operation = AdministrationScope(app, "application-alpha"))
        {
            var database = operation.ServiceProvider.GetRequiredService<SalesDbContext>();
            var commands = operation.ServiceProvider.GetRequiredService<IDraftOrderCommands>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var staged = Assert.IsType<DraftOrderChangeResult.Changed>(
                await commands.CreateNewAsync(
                    new(
                        create.OperationId,
                        create.CustomerId,
                        create.Currency,
                        create.TotalLimit,
                        create.Lines
                    ),
                    Token
                )
            );
            stagedId = staged.Proposed.Id;
            await database.SaveChangesAsync(Token);

            retry = CreateDraftAsync(client, session, create);
            await LocalWorkflowProof
                .EventuallyAsync(
                    async () =>
                        await LocalWorkflowProof.CountAsync(
                            connection,
                            """
                            SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted
                            AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                            """,
                            Token
                        ) == 1,
                    Token
                )
                .WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.False(retry.IsCompleted);
            if (rollback)
                await transaction.RollbackAsync(Token);
            else
                await transaction.CommitAsync(Token);
        }

        var committed = await retry;
        if (rollback)
            Assert.NotEqual(stagedId, committed.Id);
        else
            Assert.Equal(stagedId, committed.Id);

        Assert.Equal(committed.Id, (await CreateDraftAsync(client, session, create)).Id);
        Assert.Equal(1, committed.Version);
        Assert.Equal(
            2L, // The seeded North draft and exactly one committed create.
            await LocalWorkflowProof.CountAsync(
                connection,
                "SELECT count(*) FROM sales.draft_orders WHERE organization_key = 'wholesale-alpha'",
                Token
            )
        );

        await using var observer = AdministrationScope(app, "application-alpha");
        var db = observer.ServiceProvider.GetRequiredService<SalesDbContext>();
        string input = await db
            .Database.SqlQuery<string>(
                $"""
                SELECT input AS "Value" FROM sales.command_receipts
                WHERE organization_key = 'wholesale-alpha' AND operation_id = {create.OperationId}
                """
            )
            .SingleAsync(Token);
        Assert.Equal(
            $$"""{"CustomerId":"{{create.CustomerId:D}}","Currency":"EUR","TotalLimit":100,"Lines":[{"Id":"{{create.Lines[0].Id:D}}","Sku":"DEMO-NOTEBOOK","Quantity":1,"UnitPrice":20}]}""",
            input
        );

        using var changed = ProductOrderRequest(
            session,
            HttpMethod.Post,
            DraftCollection(),
            create with
            {
                TotalLimit = 200,
            }
        );
        using var conflict = await client.SendAsync(changed, Token);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
    }

    [Fact]
    public async Task DraftCreateRejectsClientAssignedIdentityAndLeavesRejectedKeysReusable()
    {
        await using var app = await StartAsync();
        using var client = SecureClient(app);
        var session = await IssueTokenAsync(app, client);
        var create = NewDraftRequest();

        foreach (
            var (field, value) in new[]
            {
                ("id", Guid.NewGuid().ToString("D")),
                ("code", "LEGACY-CODE"),
            }
        )
        {
            JsonObject body = JsonSerializer
                .SerializeToNode(create, JsonSerializerOptions.Web)!
                .AsObject();
            body[field] = value;
            using var request = ProductOrderRequest(
                session,
                HttpMethod.Post,
                DraftCollection(),
                body
            );
            using var response = await client.SendAsync(request, Token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        foreach (
            var invalid in new[]
            {
                create with
                {
                    OperationId = Guid.Empty,
                },
                create with
                {
                    Lines = [create.Lines[0] with { Sku = null! }],
                },
                create with
                {
                    Lines = [create.Lines[0] with { Sku = "UNKNOWN-SKU" }],
                },
            }
        )
        {
            using var request = ProductOrderRequest(
                session,
                HttpMethod.Post,
                DraftCollection(),
                invalid
            );
            using var response = await client.SendAsync(request, Token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        await CreateDraftAsync(client, session, create);
    }

    [Fact]
    public async Task SubmitWithoutAnAllowanceInTheDraftCurrencyReturnsConflictWithoutChanges()
    {
        await using var app = await StartAsync();
        await using (var setup = AdministrationScope(app, "application-alpha"))
        {
            var database = setup.ServiceProvider.GetRequiredService<SalesDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            SalesDemoSeed.StageOrderAllowance(database, 50);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        using var client = SecureClient(app);
        var session = await IssueTokenAsync(app, client);
        string connection = app.Configuration.GetConnectionString("Access")!;
        // Any valid currency may be drafted; only submission requires a matching allowance.
        var created = await CreateDraftAsync(
            client,
            session,
            NewDraftRequest() with
            {
                Currency = "USD",
            }
        );
        Assert.Equal("USD", created.Currency);

        string path = DraftCollection() + "/" + created.Id.ToString("D");
        Guid submissionId = Guid.NewGuid();
        using (
            var request = ProductOrderRequest(
                session,
                HttpMethod.Post,
                path + "/submit",
                new SubmitDraft(1, submissionId)
            )
        )
        using (var response = await client.SendAsync(request, Token))
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal(
                "application/problem+json",
                response.Content.Headers.ContentType?.MediaType
            );
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.Equal(
                "No order allowance exists for the draft currency.",
                problem.GetProperty("title").GetString()
            );
        }

        using (var read = Request(app, path, "https://identity.test"))
        using (var response = await client.SendAsync(read, Token))
        {
            var unchanged = (await response.Content.ReadFromJsonAsync<DraftOrder>(Token))!;
            Assert.False(unchanged.IsSubmitted);
            Assert.Equal(1, unchanged.Version);
        }

        Assert.Equal(
            0L,
            await LocalWorkflowProof.CountAsync(
                connection,
                $"SELECT count(*) FROM sales.command_receipts WHERE operation_id = '{submissionId:D}'",
                Token
            )
        );
        Assert.Equal(
            1L, // The EUR allowance is neither substituted nor reserved.
            await LocalWorkflowProof.CountAsync(
                connection,
                "SELECT count(*) FROM sales.customer_order_allowances WHERE organization_key = 'wholesale-alpha' AND reserved = 0",
                Token
            )
        );
    }

    [Fact]
    public async Task DraftLineMaximumRejectsCreateAndBatchEditsBeforeAnyChange()
    {
        await using var app = await StartAsync();
        using var client = SecureClient(app);
        var session = await IssueTokenAsync(app, client);
        string connection = app.Configuration.GetConnectionString("Access")!;
        const string drafts =
            "SELECT count(*) FROM sales.draft_orders WHERE organization_key = 'wholesale-alpha'";
        long before = await LocalWorkflowProof.CountAsync(connection, drafts, Token);
        var oversized = NewDraftRequest() with
        {
            Lines =
            [
                .. Enumerable
                    .Range(0, 1_001)
                    .Select(_ => new DraftOrderLine(Guid.NewGuid(), "DEMO-NOTEBOOK", 1, 0)),
            ],
        };
        using (
            var request = ProductOrderRequest(
                session,
                HttpMethod.Post,
                DraftCollection(),
                oversized
            )
        )
        using (var response = await client.SendAsync(request, Token))
            await AssertLineMaximumProblemAsync(response);

        Assert.Equal(before, await LocalWorkflowProof.CountAsync(connection, drafts, Token));
        Assert.Equal(
            0L,
            await LocalWorkflowProof.CountAsync(
                connection,
                $"SELECT count(*) FROM sales.command_receipts WHERE operation_id = '{oversized.OperationId:D}'",
                Token
            )
        );

        // The rejected create consumed nothing, so its key still creates a draft at the maximum.
        var created = await CreateDraftAsync(
            client,
            session,
            oversized with
            {
                Lines = oversized.Lines[..1_000],
            }
        );
        Assert.Equal(1_000, created.Lines.Count);

        string path = DraftCollection() + "/" + created.Id.ToString("D");
        using (
            var request = ProductOrderRequest(
                session,
                HttpMethod.Put,
                path + "/lines",
                new DraftLinesEdit(1, [oversized.Lines[1_000]], [], [])
            )
        )
        using (var response = await client.SendAsync(request, Token))
            await AssertLineMaximumProblemAsync(response);

        using (var read = Request(app, path, "https://identity.test"))
        using (var response = await client.SendAsync(read, Token))
        {
            var unchanged = (await response.Content.ReadFromJsonAsync<DraftOrder>(Token))!;
            Assert.Equal(1, unchanged.Version);
            Assert.Equal(1_000, unchanged.Lines.Count);
        }

        Assert.Equal(
            1_000L,
            await LocalWorkflowProof.CountAsync(
                connection,
                $"SELECT count(*) FROM sales.draft_order_lines WHERE order_id = '{created.Id:D}'",
                Token
            )
        );

        static async Task AssertLineMaximumProblemAsync(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "application/problem+json",
                response.Content.Headers.ContentType?.MediaType
            );
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.Equal(
                "A draft can contain at most 1000 lines.",
                Assert
                    .Single(problem.GetProperty("errors").GetProperty("lines").EnumerateArray())
                    .GetString()
            );
        }
    }

    [Fact]
    public async Task DraftCreateRetryKeysBelongToTheAdmittedCreatorAndOrganization()
    {
        await using var app = await StartAsync();
        await ExecuteAsync(
            app,
            """
            INSERT INTO access.memberships (id, organization_id, user_id, status)
            VALUES (gen_random_uuid(), 'wholesale-alpha', 'application-beta', 1);
            """
        );
        using var client = SecureClient(app);
        var alpha = await IssueTokenAsync(app, client);
        var beta = await IssueTokenAsync(app, client, "https://other-identity.test");
        var create = NewDraftRequest();
        var alphaDraft = await CreateDraftAsync(client, alpha, create);
        var betaDraft = await CreateDraftAsync(client, beta, create);
        Assert.NotEqual(alphaDraft.Id, betaDraft.Id);
        Assert.NotEqual(alphaDraft.Code, betaDraft.Code);
        var linked = await IssueTokenAsync(app, client, "https://linked-identity.test");
        Assert.Equal(alphaDraft.Id, (await CreateDraftAsync(client, linked, create)).Id);
        Assert.Equal(betaDraft.Id, (await CreateDraftAsync(client, beta, create)).Id);

        using (
            var read = Request(
                app,
                $"{DraftCollection()}/{alphaDraft.Id:D}",
                "https://other-identity.test"
            )
        )
        using (var denied = await client.SendAsync(read, Token))
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        var southDraft = await CreateDraftAsync(
            client,
            alpha,
            create with
            {
                CustomerId = SalesDemoSeed.BetaCustomerId,
            },
            "south-supply"
        );
        Assert.NotEqual(alphaDraft.Id, southDraft.Id);
    }

    [Fact]
    public async Task DraftCreateReplayStillRequiresAdmissionAntiforgeryAndEditGrant()
    {
        await using var app = await StartAsync();
        await PrepareMembershipsAsync(app);
        using var client = SecureClient(app);
        var session = await IssueTokenAsync(app, client);
        var other = await IssueTokenAsync(app, client, "https://other-identity.test");
        var create = NewDraftRequest();
        var draft = await CreateDraftAsync(client, session, create);

        using (
            var invalidToken = ProductOrderRequest(
                other with
                {
                    AuthenticationCookie = session.AuthenticationCookie,
                },
                HttpMethod.Post,
                DraftCollection(),
                create
            )
        )
        using (var denied = await client.SendAsync(invalidToken, Token))
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);

        Assert.IsType<MembershipChangeResult.Changed>(await ChangeMembershipAsync(app, true, 1));
        using (
            var suspended = ProductOrderRequest(session, HttpMethod.Post, DraftCollection(), create)
        )
        using (var denied = await client.SendAsync(suspended, Token))
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        Assert.IsType<MembershipChangeResult.Changed>(await ChangeMembershipAsync(app, false, 2));
        Assert.Equal(draft.Id, (await CreateDraftAsync(client, session, create)).Id);

        await ExecuteAsync(
            app,
            """
            DELETE FROM sales.draft_order_grants
            WHERE organization_key = 'wholesale-alpha' AND order_id = @draft AND subject_key = 'application-alpha';
            """,
            new NpgsqlParameter("draft", draft.Id)
        );
        using var revoked = ProductOrderRequest(
            session,
            HttpMethod.Post,
            DraftCollection(),
            create
        );
        using var unavailable = await client.SendAsync(revoked, Token);
        Assert.Equal(HttpStatusCode.NotFound, unavailable.StatusCode);
        Assert.Empty(await unavailable.Content.ReadAsStringAsync(Token));

        using var changed = ProductOrderRequest(
            session,
            HttpMethod.Post,
            DraftCollection(),
            create with
            {
                TotalLimit = 200,
            }
        );
        using var conflict = await client.SendAsync(changed, Token);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Empty(await conflict.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task RestrictedSalesHttpModeRetainsItsExplicitExistingDraftScope()
    {
        await using var proof = await StartRowSecurityAsync();
        var endpoints = proof
            .App.Services.GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>()
            .ToArray();
        Assert.Contains(endpoints, endpoint =>
            endpoint.RoutePattern.RawText == "/organizations/{organization}/draft-orders"
        );
        Assert.DoesNotContain(endpoints, endpoint =>
            endpoint.RoutePattern.RawText!.StartsWith(
                "/organizations/{organization}/draft-orders",
                StringComparison.Ordinal
            )
            && endpoint
                .Metadata.GetMetadata<HttpMethodMetadata>()!
                .HttpMethods.Contains("POST", StringComparer.Ordinal)
        );
        var before = await proof.ScalarAsync<long>("SELECT count(*) FROM sales.draft_orders");
        using var client = SecureClient(proof.App);
        var session = await IssueTokenAsync(proof.App, client);
        using var request = ProductOrderRequest(
            session,
            HttpMethod.Post,
            "/organizations/north-supply/draft-orders",
            new { }
        );
        using var response = await client.SendAsync(request, Token);
        // With no matched organization endpoint the native tenant middleware rejects this generated route.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            before,
            await proof.ScalarAsync<long>("SELECT count(*) FROM sales.draft_orders")
        );
    }

    private static string DraftCollection(string organization = "north-supply") =>
        $"/organizations/{organization}/draft-orders";

    private static CreateDraftBody NewDraftRequest() =>
        new(
            Guid.NewGuid(),
            SalesDemoSeed.AlphaCustomerId,
            "EUR",
            100,
            [new(Guid.NewGuid(), "DEMO-NOTEBOOK", 1, 20)]
        );

    private static async Task<DraftOrder> CreateDraftAsync(
        HttpClient client,
        ProtectedSession session,
        CreateDraftBody create,
        string organization = "north-supply"
    )
    {
        using var request = ProductOrderRequest(
            session,
            HttpMethod.Post,
            DraftCollection(organization),
            create
        );
        using var response = await client.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<DraftOrder>(Token))!;
    }

    private sealed record CreateDraftBody(
        Guid OperationId,
        Guid CustomerId,
        string Currency,
        decimal TotalLimit,
        DraftOrderLine[] Lines
    );

    private static HttpRequestMessage ProductOrderRequest<T>(
        ProtectedSession session,
        HttpMethod method,
        string path,
        T body
    )
    {
        var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
        request.Headers.Add(
            "Cookie",
            session.AuthenticationCookie + "; " + session.AntiforgeryCookie
        );
        request.Headers.Add("X-CSRF-TOKEN", session.RequestToken);
        return request;
    }
}
