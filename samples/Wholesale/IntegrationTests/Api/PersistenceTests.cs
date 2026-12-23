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
    [Theory]
    [InlineData("external-pair", PostgresErrorCodes.UniqueViolation)]
    [InlineData("current-membership", PostgresErrorCodes.UniqueViolation)]
    [InlineData("organization-slug", PostgresErrorCodes.UniqueViolation)]
    [InlineData("external-user", PostgresErrorCodes.ForeignKeyViolation)]
    [InlineData("membership-user", PostgresErrorCodes.ForeignKeyViolation)]
    [InlineData("membership-organization", PostgresErrorCodes.ForeignKeyViolation)]
    [InlineData("zero-status", PostgresErrorCodes.CheckViolation)]
    [InlineData("undefined-status", PostgresErrorCodes.CheckViolation)]
    [InlineData("noncanonical-slug", PostgresErrorCodes.CheckViolation)]
    public async Task ActualMigrationEnforcesAccessIdentityAndMembershipInvariants(
        string invariant,
        string sqlState
    )
    {
        await using var app = await StartAsync();
        string sql = invariant switch
        {
            "external-pair" => """
                INSERT INTO access.external_identities (issuer, subject, user_id)
                VALUES ('https://identity.test', 'shared-subject', 'application-beta')
                """,
            "current-membership" => """
                INSERT INTO access.memberships (id, user_id, organization_id, status)
                VALUES (gen_random_uuid(), 'application-alpha', 'wholesale-alpha', 2)
                """,
            "organization-slug" => """
                INSERT INTO access.organizations (id, slug) VALUES ('another', 'north-supply')
                """,
            "external-user" => """
                INSERT INTO access.external_identities (issuer, subject, user_id)
                VALUES ('https://unlinked.test', 'account', 'missing-user')
                """,
            "membership-user" => """
                INSERT INTO access.memberships (id, user_id, organization_id, status)
                VALUES (gen_random_uuid(), 'missing-user', 'wholesale-alpha', 1)
                """,
            "membership-organization" => """
                INSERT INTO access.memberships (id, user_id, organization_id, status)
                VALUES (gen_random_uuid(), 'application-alpha', 'missing-organization', 1)
                """,
            "zero-status" =>
                "UPDATE access.memberships SET status = 0 WHERE user_id = 'application-alpha'",
            "undefined-status" =>
                "UPDATE access.memberships SET status = 4 WHERE user_id = 'application-alpha'",
            "noncanonical-slug" =>
                "UPDATE access.organizations SET slug = 'NORTH-SUPPLY' WHERE id = 'wholesale-alpha'",
            _ => throw new ArgumentOutOfRangeException(nameof(invariant)),
        };
        var failure = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(app, sql));
        Assert.Equal(sqlState, failure.SqlState);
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

    [Fact]
    public async Task OrdinaryHttpStartupRefusesAnUnprovisionedDatabaseWithoutMigratingIt()
    {
        var logins = await NewLoginsAsync();
        await Assert.ThrowsAnyAsync<Exception>(() =>
            StartAsync(logins: logins, initialize: false, provision: false)
        );
        await using var connection = new NpgsqlConnection(logins.Owner);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            """
            SELECT NOT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname IN ('access', 'inventory', 'sales'))
                AND NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname IN (@access, @sales))
            """,
            connection
        );
        command.Parameters.AddWithValue(
            "access",
            new NpgsqlConnectionStringBuilder(logins.Access).Username!
        );
        command.Parameters.AddWithValue(
            "sales",
            new NpgsqlConnectionStringBuilder(logins.Sales).Username!
        );
        Assert.Equal(true, await command.ExecuteScalarAsync(Token));
    }
}
