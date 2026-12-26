using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Api.Endpoints;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Tests.Api;

// Composes: ActorIdentity and Tenancy.
// Protects: private draft permissions and antiforgery.
public sealed class DraftOrderTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static string DraftPath(string organization = "north-supply") =>
        $"/organizations/{organization}/draft-orders/{DraftOrderAccessDemoSeed.OrderId:D}";

    [Fact]
    public async Task MembershipAdministrator_ReadingAPrivateDraft_IsNotFound()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await MembershipTests.PrepareMembershipsAsync(app);
        using var client = app.SecureClient();
        using var request = app.Request(DraftPath(), MembershipTests.AdministratorIssuer);
        using var response = await client.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Suspension_AfterAnOperationIsAdmitted_StopsNewRequestsButNotThatOperation()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await MembershipTests.PrepareMembershipsAsync(app);
        await using var operation = app.Services.CreateAsyncScope();
        var access = operation.ServiceProvider.GetRequiredService<IApplicationAccess>();
        var user = await access.ResolveUserAsync(
            new("https://identity.test", "shared-subject"),
            Token
        );
        operation
            .ServiceProvider.GetRequiredService<IActorContextInitializer>()
            .Initialize(new(Actor.Human(new(user!.Value))));
        var organization = await access.ResolveMemberOrganizationAsync(user, "north-supply", Token);
        Assert.NotNull(organization);
        operation
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new(organization.Value)));
        Assert.IsType<MembershipChangeResult.Changed>(
            await MembershipTests.ChangeMembershipAsync(app, true, 1)
        );
        var draft = await ApiHost.InSalesTransactionAsync(operation, () =>
            operation
                .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
                .ReadAsync(DraftOrderAccessDemoSeed.OrderId, Token)
        );
        Assert.Equal(40, draft!.Total);
        Assert.Equal(
            "wholesale-alpha",
            operation
                .ServiceProvider.GetRequiredService<ITenantContextAccessor>()
                .Current.RequireTenant()
                .Value
        );
        using var client = app.SecureClient();
        using var next = app.Request(DraftPath(), "https://identity.test");
        using var denied = await client.SendAsync(next, Token);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
    }

    [Fact]
    public async Task ActiveMember_WithoutADraftGrant_NeitherReadsNorListsTheDraft()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.SecureClient();
        using (var own = app.Request(DraftPath(), "https://identity.test"))
        using (var response = await client.SendAsync(own, Token))
        {
            response.EnsureSuccessStatusCode();
            Assert.Equal(40, (await response.Content.ReadFromJsonAsync<DraftOrder>(Token))!.Total);
        }

        // Alpha is an active South member, but the identically keyed South draft belongs to Beta.
        using (var foreign = app.Request(DraftPath("south-supply"), "https://identity.test"))
        using (var response = await client.SendAsync(foreign, Token))
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        using (
            var list = app.Request(
                "/organizations/south-supply/draft-orders?limit=1",
                "https://identity.test"
            )
        )
        using (var response = await client.SendAsync(list, Token))
        {
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<DraftOrderPage>(Token);
            Assert.Equal(0, page!.TotalCount);
            Assert.Empty(page.Items);
        }

        using var beta = app.Request(DraftPath("south-supply"), "https://other-identity.test");
        using var betaResponse = await client.SendAsync(beta, Token);
        betaResponse.EnsureSuccessStatusCode();
        Assert.Equal(70, (await betaResponse.Content.ReadFromJsonAsync<DraftOrder>(Token))!.Total);
    }

    [Fact]
    public async Task DraftReadGrant_OverHttpAndInADirectCall_AllowsNoLineChange()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await app.ExecuteAsync(
            """
            INSERT INTO access.memberships (id, organization_id, user_id, status)
            VALUES (gen_random_uuid(), 'wholesale-alpha', 'application-beta', 1);
            INSERT INTO sales.draft_order_grants (organization_key, order_id, subject_kind, subject_key, permission)
            VALUES ('wholesale-alpha', @order, 2, 'application-beta', 1);
            """,
            new NpgsqlParameter("order", DraftOrderAccessDemoSeed.OrderId)
        );
        using var client = app.SecureClient();
        using (var read = app.Request(DraftPath(), "https://other-identity.test"))
        using (var response = await client.SendAsync(read, Token))
            response.EnsureSuccessStatusCode();

        var reader = await app.IssueTokenAsync(client, "https://other-identity.test");
        using (var change = DraftEditRequest(reader))
        using (var response = await client.SendAsync(change, Token))
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        await using (var direct = MembershipTests.AdministrationScope(app, "application-beta"))
        {
            var database = direct.ServiceProvider.GetRequiredService<SalesDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.IsType<DraftOrderChangeResult.NotFound>(
                await direct
                    .ServiceProvider.GetRequiredService<DraftOrderStaging>()
                    .ChangeLinesAsync(
                        new(
                            DraftOrderAccessDemoSeed.OrderId,
                            1,
                            [
                                new DraftOrderLineChange.Change(
                                    DraftOrderAccessDemoSeed.LineId,
                                    2,
                                    25
                                ),
                            ]
                        ),
                        Token
                    )
            );
            Assert.False(database.ChangeTracker.HasChanges());
        }

        var editor = await app.IssueTokenAsync(client);
        using (var change = DraftEditRequest(editor))
        using (var response = await client.SendAsync(change, Token))
        {
            response.EnsureSuccessStatusCode();
            var draft = await response.Content.ReadFromJsonAsync<DraftOrder>(Token);
            Assert.Equal(2, draft!.Version);
            Assert.Equal(50, draft.Total);
        }

        using var stale = DraftEditRequest(editor);
        using var conflict = await client.SendAsync(stale, Token);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
    }

    [Fact]
    public async Task PrivateDraftRoutes_WithoutASignIn_AreUnauthorized()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.SecureClient();
        const string collection = "/organizations/north-supply/draft-orders";
        var answers = new List<string>();
        foreach (
            var (method, path) in new[]
            {
                (HttpMethod.Get, collection),
                (HttpMethod.Get, DraftPath()),
                (HttpMethod.Post, collection),
                (HttpMethod.Post, DraftPath() + "/submit"),
                (HttpMethod.Put, DraftPath() + "/lines"),
            }
        )
        {
            using var request = new HttpRequestMessage(method, path);
            using var response = await client.SendAsync(request, Token);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
                answers.Add($"{method} {path}: {response.StatusCode}");
        }

        Assert.True(answers.Count == 0, string.Join(Environment.NewLine, answers));
    }

    [Fact]
    public async Task DraftRequest_MissingAntiforgeryOrOverTheListLimit_IsABadRequest()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.SecureClient();
        var session = await app.IssueTokenAsync(client);
        using (var edit = DraftEditRequest(session))
        {
            edit.Headers.Remove("X-CSRF-TOKEN");
            using var denied = await client.SendAsync(edit, Token);
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        }

        using var list = app.Request(
            "/organizations/north-supply/draft-orders?limit=101",
            "https://identity.test"
        );
        using var invalid = await client.SendAsync(list, Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task DraftEditAndSubmit_OverHttp_EachStartOneSalesTransaction()
    {
        var transactions = new TransactionCounter();
        await using var app = await ApiHost.StartAsync(postgres, configureHost: builder =>
            builder.ConfigureServices(services =>
                services.ConfigureDbContext<SalesDbContext>(options =>
                    options.AddInterceptors(transactions)
                )
            )
        );
        using var client = app.SecureClient();
        var session = await app.IssueTokenAsync(client);
        transactions.Started = 0;
        using (var change = DraftEditRequest(session))
        using (var response = await client.SendAsync(change, Token))
            response.EnsureSuccessStatusCode();

        Assert.Equal(1, transactions.Started);
        transactions.Started = 0;
        using (
            var submit = session.Request(
                HttpMethod.Post,
                DraftPath() + "/submit",
                new SubmitDraft(2, Guid.NewGuid())
            )
        )
        using (var response = await client.SendAsync(submit, Token))
        {
            // The seed has no order allowance, so the reaction rejects the submission.
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }

        Assert.Equal(1, transactions.Started);
    }

    private sealed class TransactionCounter : DbTransactionInterceptor
    {
        internal int Started;

        public override DbTransaction TransactionStarted(
            DbConnection connection,
            TransactionEndEventData eventData,
            DbTransaction result
        )
        {
            Interlocked.Increment(ref Started);
            return result;
        }

        public override ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection,
            TransactionEndEventData eventData,
            DbTransaction result,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref Started);
            return ValueTask.FromResult(result);
        }
    }

    internal static HttpRequestMessage DraftEditRequest(ProtectedSession session) =>
        session.Request(
            HttpMethod.Put,
            DraftPath() + "/lines",
            new DraftLinesEdit(
                1,
                [],
                [new DraftOrderLineEdit(DraftOrderAccessDemoSeed.LineId, 2, 25)],
                []
            )
        );
}
