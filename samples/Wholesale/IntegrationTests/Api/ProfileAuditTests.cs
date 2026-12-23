using System.Net;
using Gloaming.ActorIdentity;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Api.Endpoints;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

// Composes: ActorIdentity, Tenancy and Auditing.
// Protects: the accepted profile-change audit.
public sealed class ProfileAuditTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AcceptedProfileChangeRetainsTrustedActorTenantAndVersionWithoutPrivateText()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.SecureClient();
        var before = await ProfileTests.ReadProfileAsync(app, client);
        var session = await app.IssueTokenAsync(client);
        using var request = ProfileTests.EditRequest(session);
        using var response = await client.SendAsync(request, Token);
        response.EnsureSuccessStatusCode();

        var audit = Assert.Single(await ReadAuditsAsync(app));
        Assert.NotEqual(Guid.Empty, audit.Id);
        Assert.Equal(ActorKind.Human, audit.ActorKind);
        Assert.Equal("application-alpha", audit.ActorKey);
        Assert.Null(audit.InitiatorKind);
        Assert.Equal("wholesale-alpha", audit.TenantKey);
        Assert.Equal("sales", audit.Source);
        Assert.Equal("customer-profile.changed", audit.Action);
        Assert.Equal("customer", audit.SubjectType);
        Assert.Equal(before.CustomerId.ToString("D"), audit.SubjectKey);
        Assert.Equal("accepted", audit.Outcome);
        Assert.Equal(1, audit.SchemaVersion);
        Assert.Null(audit.ReasonCode);
        Assert.Equal(before.AddressId, audit.Details.GetProperty("AddressId").GetGuid());
        Assert.Equal(1, audit.Details.GetProperty("PreviousVersion").GetInt64());
        Assert.Equal(2, audit.Details.GetProperty("Version").GetInt64());
        Assert.Equal(3, audit.Details.EnumerateObject().Count());
        Assert.Empty(await ReadAuditsAsync(app, "wholesale-beta"));
        Assert.Equal(2, (await ProfileTests.ReadProfileAsync(app, client)).Version);

        foreach (long version in new[] { 1, 3 })
        {
            using var mismatched = ProfileTests.EditRequest(
                session,
                new ProfileEdit(before.AddressId, version, "Loser", "Loser street")
            );
            using var conflict = await client.SendAsync(mismatched, Token);
            Assert.Equal((version, HttpStatusCode.Conflict), (version, conflict.StatusCode));
        }

        Assert.Single(await ReadAuditsAsync(app));
    }

    [Fact]
    public async Task AuditInsertFaultAfterCustomerSaveRollsBackProfileAndFreshRequestRecovers()
    {
        await using var app = await ApiHost.StartAsync(postgres);
        using var client = app.SecureClient();
        var before = await ProfileTests.ReadProfileAsync(app, client);
        var session = await app.IssueTokenAsync(client);
        await app.ExecuteAsync(
            "ALTER TABLE sales.audit_entries ADD CONSTRAINT proof_audit CHECK (schema_version > 1)"
        );
        using var request = ProfileTests.EditRequest(session);
        using var failed = await client.SendAsync(request, Token);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(before, await ProfileTests.ReadProfileAsync(app, client));
        Assert.Empty(await ReadAuditsAsync(app));
        await app.ExecuteAsync("ALTER TABLE sales.audit_entries DROP CONSTRAINT proof_audit");
        using var retry = ProfileTests.EditRequest(session);
        using var recovered = await client.SendAsync(retry, Token);
        recovered.EnsureSuccessStatusCode();
        Assert.Equal(2, (await ProfileTests.ReadProfileAsync(app, client)).Version);
        Assert.Single(await ReadAuditsAsync(app));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("anonymous")]
    [InlineData("system")]
    public async Task ConsumerHumanRequirementRejectsOtherActorsBeforeMutation(string actor)
    {
        await using var app = await ApiHost.StartAsync(postgres);
        await using var scope = app.Services.CreateAsyncScope();
        scope
            .ServiceProvider.GetRequiredService<ITenantContextInitializer>()
            .Initialize(TenantContext.ForTenant(new TenantId("wholesale-alpha")));
        if (actor != "missing")
            scope
                .ServiceProvider.GetRequiredService<IActorContextInitializer>()
                .Initialize(
                    new ActorContext(
                        actor == "anonymous" ? Actor.Anonymous : Actor.System(new ActorId("worker"))
                    )
                );

        var profiles = scope.ServiceProvider.GetRequiredService<ICustomerProfiles>();
        var before = await ApiHost.InSalesTransactionAsync(scope, () =>
            profiles.ReadAsync(SalesDemoSeed.AlphaCustomerId, Token)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            profiles.ChangeAsync(
                new CustomerProfileChange(
                    SalesDemoSeed.AlphaCustomerId,
                    SalesDemoSeed.AlphaAddressId,
                    1,
                    "Change",
                    "Street"
                ),
                Token
            )
        );
        Assert.Equal(
            before,
            await ApiHost.InSalesTransactionAsync(scope, () =>
                profiles.ReadAsync(SalesDemoSeed.AlphaCustomerId, Token)
            )
        );
        Assert.Empty(await ReadAuditsAsync(app));
    }

    private static async Task<AuditRecord[]> ReadAuditsAsync(
        ApiHost app,
        string tenant = "wholesale-alpha"
    )
    {
        await using var sales = app.OwnerSales(tenant);
        return await sales.Set<AuditRecord>().AsNoTracking().ToArrayAsync(Token);
    }
}
