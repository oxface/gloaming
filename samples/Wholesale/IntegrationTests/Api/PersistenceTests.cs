using System.Net;
using System.Net.Http.Json;
using Gloaming.ActorIdentity;
using Gloaming.Samples.Wholesale.Access.Persistence;
using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

// Composes: ActorIdentity and Tenancy admission.
// Protects: Access schema invariants and finite setup.
public sealed partial class CompositionTests
{
    [Fact]
    public async Task ActualMigrationEnforcesAccessIdentityAndMembershipInvariants()
    {
        await using var app = await StartAsync();
        foreach (
            var (sql, state) in new[]
            {
                (
                    """
                    INSERT INTO access.external_identities (issuer, subject, user_id)
                    VALUES ('https://identity.test', 'shared-subject', 'application-beta')
                    """,
                    PostgresErrorCodes.UniqueViolation
                ),
                (
                    """
                    INSERT INTO access.memberships (id, user_id, organization_id, status)
                    VALUES (gen_random_uuid(), 'application-alpha', 'wholesale-alpha', 2)
                    """,
                    PostgresErrorCodes.UniqueViolation
                ),
                (
                    """
                    INSERT INTO access.organizations (id, slug) VALUES ('another', 'north-supply')
                    """,
                    PostgresErrorCodes.UniqueViolation
                ),
                (
                    """
                    INSERT INTO access.external_identities (issuer, subject, user_id)
                    VALUES ('https://unlinked.test', 'account', 'missing-user')
                    """,
                    PostgresErrorCodes.ForeignKeyViolation
                ),
                (
                    """
                    INSERT INTO access.memberships (id, user_id, organization_id, status)
                    VALUES (gen_random_uuid(), 'missing-user', 'wholesale-alpha', 1)
                    """,
                    PostgresErrorCodes.ForeignKeyViolation
                ),
                (
                    """
                    INSERT INTO access.memberships (id, user_id, organization_id, status)
                    VALUES (gen_random_uuid(), 'application-alpha', 'missing-organization', 1)
                    """,
                    PostgresErrorCodes.ForeignKeyViolation
                ),
                (
                    "UPDATE access.memberships SET status = 0 WHERE user_id = 'application-alpha'",
                    PostgresErrorCodes.CheckViolation
                ),
                (
                    "UPDATE access.memberships SET status = 4 WHERE user_id = 'application-alpha'",
                    PostgresErrorCodes.CheckViolation
                ),
                (
                    "UPDATE access.organizations SET slug = 'NORTH-SUPPLY' WHERE id = 'wholesale-alpha'",
                    PostgresErrorCodes.CheckViolation
                ),
            }
        )
        {
            var failure = await Record.ExceptionAsync(() => ExecuteAsync(app, sql));
            Assert.Equal((sql, state), (sql, (failure as PostgresException)?.SqlState));
        }

        using var client = app.GetTestClient();
        using var request = Request(
            app,
            "/organizations/north-supply/identity",
            "https://identity.test"
        );
        using var response = await client.SendAsync(request, Token);
        response.EnsureSuccessStatusCode();
        Assert.Equal(
            new TenantIdentityResponse(ActorKind.Human, "application-alpha", "wholesale-alpha"),
            await response.Content.ReadFromJsonAsync<TenantIdentityResponse>(Token)
        );
    }
}
