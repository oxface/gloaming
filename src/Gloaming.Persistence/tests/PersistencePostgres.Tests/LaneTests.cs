using System.Data;
using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

// Tenantless lanes with exempt-role policies (ADR 0041). The lane context and its separate
// login read and write across tenants; the ordinary runtime login stays tenant-scoped, can't
// assume the lane role, and fails verification once it becomes a member of it.
public sealed class LaneTests(PostgreSqlFixture postgres)
{
    private const string Accounts = "workspace.accounts";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheLaneReadsAndWritesAcrossTenantsThroughItsOwnContextAndLogin()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        // The deployment check the host runs with the lane's connection string.
        await TenantRowSecurityInventory.VerifyLaneAsync(
            proof.Lane,
            AccountsDatabase.LaneRole,
            Token
        );
        await using (var lane = Lane(proof.Lane))
        {
            Assert.Equal(
                ["Alpha", "Beta"],
                await lane
                    .Database.Accounts.OrderBy(row => row.Name)
                    .Select(row => row.Name)
                    .ToArrayAsync(Token)
            );
            // The synchronous open is verified the same way.
            Assert.Equal(2, lane.Database.Accounts.Count());

            // Writes for both tenants in one save, without a caller transaction: the exempt
            // policy's WITH CHECK (true) admits any owner, and the lane validates no ownership.
            var alpha = await lane.Database.Accounts.SingleAsync(
                row => row.Id == AccountsDatabase.AlphaAccount,
                Token
            );
            alpha.Name = "Alpha renamed by lane";
            lane.Database.Accounts.Add(
                new Account
                {
                    Id = Guid.NewGuid(),
                    TenantId = AccountsDatabase.Beta,
                    Name = "Beta added by lane",
                }
            );
            await lane.Database.SaveChangesAsync(Token);

            // A lane-begun transaction is verified as well, and it can transfer ownership.
            await using var transaction = await lane.Database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                1,
                await lane
                    .Database.Accounts.Where(row => row.Id == AccountsDatabase.BetaAccount)
                    .ExecuteUpdateAsync(
                        update => update.SetProperty(row => row.TenantId, AccountsDatabase.Alpha),
                        Token
                    )
            );
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(
            "Alpha renamed by lane,Beta,Beta added by lane",
            await proof.AdminNamesAsync(Token)
        );

        // The ordinary runtime login in the tenant context still sees only its tenant's rows.
        await using (var tenant = new AccountsOperation(proof.Runtime, AccountsDatabase.Alpha))
            Assert.Equal(
                ["Alpha renamed by lane", "Beta"],
                await tenant
                    .Database.Accounts.OrderBy(row => row.Name)
                    .Select(row => row.Name)
                    .ToArrayAsync(Token)
            );

        await using (var tenant = new AccountsOperation(proof.Runtime, AccountsDatabase.Beta))
        {
            Assert.Equal(
                ["Beta added by lane"],
                await tenant.Database.Accounts.Select(row => row.Name).ToArrayAsync(Token)
            );
            // Its policy still rejects a foreign owner, even through raw SQL.
            await using var transaction = await tenant.Database.Database.BeginTransactionAsync(
                Token
            );
            var insert = await Assert.ThrowsAsync<PostgresException>(() =>
                tenant.Database.Database.ExecuteSqlAsync(
                    $"INSERT INTO workspace.accounts (id, tenant_id, name) VALUES ({Guid.NewGuid()}, {AccountsDatabase.Alpha}, 'Foreign')",
                    Token
                )
            );
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, insert.SqlState);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheLaneContextWithTheOrdinaryRuntimeLoginFailsAtTheOpenAndClosesIt(
        bool asynchronous
    )
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using var lane = Lane(proof.Runtime);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            if (asynchronous)
                await lane.Database.Accounts.CountAsync(Token);
            else
                _ = lane.Database.Accounts.Count();
        });
        Assert.Contains(
            $"login {proof.Role} does not hold the privileges of exempt role {AccountsDatabase.LaneRole}",
            failure.Message,
            StringComparison.Ordinal
        );
        Assert.Equal(ConnectionState.Closed, lane.Database.Database.GetDbConnection().State);
    }

    [Fact]
    public async Task TheOrdinaryRuntimeLoginCannotAssumeTheLaneRoleOrLogin()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using (var connection = new NpgsqlConnection(proof.Runtime))
        {
            await connection.OpenAsync(Token);
            foreach (
                string statement in new[]
                {
                    $"SET ROLE {AccountsDatabase.LaneRole}",
                    $"SET SESSION AUTHORIZATION \"{proof.LaneLogin}\"",
                }
            )
            {
                await using var command = new NpgsqlCommand(statement, connection);
                var failure = await Assert.ThrowsAsync<PostgresException>(() =>
                    command.ExecuteNonQueryAsync(Token)
                );
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
            }
        }

        // The verifier certifies the same deployment and reports the table's exempt role.
        await using var model = Model(proof);
        var table = Assert.Single(
            await TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
        );
        Assert.Equal(Accounts, table.Table);
        Assert.Equal([AccountsDatabase.LaneRole], table.ExemptRoles);
    }

    // MEMBER covers every direct or transitive grant, so a membership that confers neither
    // INHERIT nor SET also fails: an administrator could later change those options.
    [Theory]
    [InlineData("GRANT {lane} TO {role}", true)]
    [InlineData(
        "CREATE ROLE {role}_group NOLOGIN; GRANT {lane} TO {role}_group; GRANT {role}_group TO {role} WITH INHERIT FALSE, SET FALSE",
        false
    )]
    public async Task VerificationFailsWhenTheRuntimeLoginBecomesAMemberOfAnExemptRole(
        string grant,
        bool canSetRole
    )
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await proof.Database.AdminSqlAsync(
            grant
                .Replace("{lane}", AccountsDatabase.LaneRole, StringComparison.Ordinal)
                .Replace("{role}", proof.Role, StringComparison.Ordinal),
            Token
        );
        await using var model = Model(proof);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
        );
        Assert.Contains(
            $"role {proof.Role}: is a member of exempt role {AccountsDatabase.LaneRole}.",
            failure.Message,
            StringComparison.Ordinal
        );

        // The direct grant is the leak the check guards against: SET ROLE now succeeds.
        await using var connection = new NpgsqlConnection(proof.Runtime);
        await connection.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            $"SET ROLE {AccountsDatabase.LaneRole}",
            connection
        );
        if (canSetRole)
            await command.ExecuteNonQueryAsync(Token);
        else
            await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Token));
    }

    [Fact]
    public async Task VerificationRejectsTheLaneLoginAsTheRuntimeLogin()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using var model = Model(proof);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, proof.Lane, Token)
        );
        Assert.Contains(
            $"role {proof.LaneLogin}: is a member of exempt role {AccountsDatabase.LaneRole}.",
            failure.Message,
            StringComparison.Ordinal
        );
    }

    public static TheoryData<string, string> ExemptFaults =>
        new()
        {
            {
                $"DROP POLICY gloaming_tenant_exempt ON {Accounts}",
                $"{Accounts}: policy gloaming_tenant_exempt is missing."
            },
            {
                Exempt("FOR ALL TO PUBLIC USING (true) WITH CHECK (true)"),
                $"{Accounts}: policy gloaming_tenant_exempt must be permissive FOR ALL TO accounts_lane; it is for PUBLIC."
            },
            {
                Exempt("FOR SELECT TO accounts_lane USING (true)"),
                $"{Accounts}: policy gloaming_tenant_exempt must be permissive FOR ALL TO accounts_lane; it is for accounts_lane."
            },
            {
                Exempt("AS RESTRICTIVE FOR ALL TO accounts_lane USING (true) WITH CHECK (true)"),
                $"{Accounts}: policy gloaming_tenant_exempt must be permissive FOR ALL TO accounts_lane;"
            },
            {
                $"CREATE ROLE {{role}}_other NOLOGIN; {Exempt("FOR ALL TO accounts_lane, {role}_other USING (true) WITH CHECK (true)")}",
                $"{Accounts}: policy gloaming_tenant_exempt must be permissive FOR ALL TO accounts_lane; it is for accounts_lane, {{role}}_other."
            },
            {
                Exempt("FOR ALL TO accounts_lane USING (tenant_id IS NOT NULL) WITH CHECK (true)"),
                $"{Accounts}: policy gloaming_tenant_exempt USING (tenant_id IS NOT NULL) is not the unconditional exempt clause."
            },
            {
                Exempt("FOR ALL TO accounts_lane USING (true)"),
                $"{Accounts}: policy gloaming_tenant_exempt WITH CHECK (none) is not the unconditional exempt clause."
            },
            {
                $"CREATE POLICY wide ON {Accounts} TO accounts_lane USING (true)",
                $"{Accounts}: extra permissive policy wide widens access."
            },
        };

    [Theory]
    [MemberData(nameof(ExemptFaults))]
    public async Task VerificationFailsOnAnExemptPolicyThatDiffersFromTheModel(
        string fault,
        string expected
    )
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await proof.Database.AdminSqlAsync(
            fault.Replace("{role}", proof.Role, StringComparison.Ordinal),
            Token
        );
        await using var model = Model(proof);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyAsync(model, proof.Runtime, Token)
        );
        Assert.Contains(
            expected.Replace("{role}", proof.Role, StringComparison.Ordinal),
            failure.Message,
            StringComparison.Ordinal
        );
    }

    public static TheoryData<string, string[]> LaneLoginFaults =>
        new()
        {
            {
                "ALTER ROLE {login} SUPERUSER",
                ["role {login}: is a superuser, which bypasses row security."]
            },
            {
                "ALTER ROLE {login} BYPASSRLS",
                ["role {login}: has BYPASSRLS, which bypasses row security."]
            },
            // A membership without INHERIT doesn't confer the role's privileges, so PostgreSQL
            // wouldn't apply the TO accounts_lane policy to this login.
            {
                "REVOKE accounts_lane FROM {login}; GRANT accounts_lane TO {login} WITH INHERIT FALSE",
                [NotHeld]
            },
            { "REVOKE accounts_lane FROM {login}", [NotHeld] },
            // Every violation is reported, not only the first.
            {
                "ALTER ROLE {login} BYPASSRLS; REVOKE accounts_lane FROM {login}",
                ["role {login}: has BYPASSRLS, which bypasses row security.", NotHeld]
            },
        };

    private const string NotHeld =
        "role {login}: does not hold the privileges of exempt role accounts_lane; grant the role to the lane login with INHERIT.";

    [Theory]
    [MemberData(nameof(LaneLoginFaults))]
    public async Task LaneVerificationRejectsALoginThatDoesNotDependOnTheExemptPolicy(
        string fault,
        string[] expected
    )
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await proof.Database.AdminSqlAsync(
            fault.Replace("{login}", $"\"{proof.LaneLogin}\"", StringComparison.Ordinal),
            Token
        );
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyLaneAsync(proof.Lane, AccountsDatabase.LaneRole, Token)
        );
        Assert.Equal(
            LaneFailure([
                .. expected.Select(violation =>
                    violation.Replace("{login}", proof.LaneLogin, StringComparison.Ordinal)
                ),
            ]),
            failure.Message
        );
    }

    // The misconfiguration the deployment check exists for: a lane bound to the ordinary runtime
    // login, which isn't a member of the exempt role.
    [Fact]
    public async Task LaneVerificationRejectsTheOrdinaryRuntimeLogin()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyLaneAsync(
                proof.Runtime,
                AccountsDatabase.LaneRole,
                Token
            )
        );
        Assert.Equal(
            LaneFailure(NotHeld.Replace("{login}", proof.Role, StringComparison.Ordinal)),
            failure.Message
        );
    }

    [Fact]
    public async Task LaneVerificationRejectsAnExemptRoleThatDoesNotExist()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyLaneAsync(proof.Lane, "missing_lane", Token)
        );
        Assert.Equal(LaneFailure("exempt role missing_lane does not exist."), failure.Message);
    }

    public static TheoryData<string, string> LoginFaults =>
        new()
        {
            { "ALTER ROLE {login} SUPERUSER", "is a superuser, which bypasses RLS" },
            { "ALTER ROLE {login} BYPASSRLS", "has BYPASSRLS" },
            // A membership without INHERIT doesn't confer the role's privileges, so PostgreSQL
            // wouldn't apply the TO accounts_lane policy to this login.
            {
                "REVOKE accounts_lane FROM {login}; GRANT accounts_lane TO {login} WITH INHERIT FALSE",
                "does not hold the privileges of exempt role accounts_lane"
            },
            { "REVOKE accounts_lane FROM {login}", "does not hold the privileges" },
        };

    [Theory]
    [MemberData(nameof(LoginFaults))]
    public async Task TheLaneRejectsALoginThatDoesNotDependOnTheExemptPolicy(
        string fault,
        string expected
    )
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await proof.Database.AdminSqlAsync(
            fault.Replace("{login}", $"\"{proof.LaneLogin}\"", StringComparison.Ordinal),
            Token
        );
        await using var lane = Lane(proof.Lane);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lane.Database.Accounts.CountAsync(Token)
        );
        Assert.StartsWith(
            "RLS lane verification failed:",
            failure.Message,
            StringComparison.Ordinal
        );
        Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
        Assert.Equal(ConnectionState.Closed, lane.Database.Database.GetDbConnection().State);
    }

    [Fact]
    public async Task TheLaneRejectsAnExemptRoleThatDoesNotExist()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using var lane = LaneOperation<AccountsLane>.Create(
            proof.Lane,
            TenantContext.Tenantless(),
            "missing_lane"
        );
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lane.Database.Accounts.CountAsync(Token)
        );
        Assert.Contains(
            "exempt role missing_lane does not exist",
            failure.Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task TheLaneRequiresAnEstablishedTenantlessContext()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using (
            var tenant = LaneOperation<AccountsLane>.Create(
                proof.Lane,
                TenantContext.ForTenant(new(AccountsDatabase.Alpha.ToString("D")))
            )
        )
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                tenant.Database.Accounts.CountAsync(Token)
            );
            Assert.Contains(
                "TenantContext.Tenantless()",
                failure.Message,
                StringComparison.Ordinal
            );
            Assert.Equal(ConnectionState.Closed, tenant.Database.Database.GetDbConnection().State);
        }

        await using (var uninitialized = LaneOperation<AccountsLane>.Create(proof.Lane, null))
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                uninitialized.Database.Accounts.CountAsync(Token)
            );
            Assert.Contains("has not been initialized", failure.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ALaneModelWithTenantOwnershipOrRlsSelectionIsRejected()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using (
            var owned = LaneOperation<AccountsDatabase>.Create(
                proof.Lane,
                TenantContext.Tenantless()
            )
        )
        {
            // Its ownership filter already requires a tenant before any connection opens...
            await Assert.ThrowsAsync<TenantRequiredException>(() =>
                owned.Database.Accounts.CountAsync(Token)
            );
            // ...and with the filter bypassed, the lane refuses the model at the open.
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                owned.Database.Accounts.IgnoreQueryFilters().CountAsync(Token)
            );
            Assert.Contains(
                "must not declare HasTenantOwnership",
                failure.Message,
                StringComparison.Ordinal
            );
            Assert.Equal(ConnectionState.Closed, owned.Database.Database.GetDbConnection().State);
        }

        await using (
            var selected = LaneOperation<PolicyLane>.Create(proof.Lane, TenantContext.Tenantless())
        )
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                selected.Database.Set<Account>().CountAsync(Token)
            );
            Assert.Contains(
                "must not select tables with WithRls or WithRlsPolicy",
                failure.Message,
                StringComparison.Ordinal
            );
        }
    }

    [Fact]
    public async Task OneContextTypeCannotInstallBothUseRlsAndUseRlsLane()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using (
            var rlsFirst = new LaneOperation<AccountsLane>(
                (provider, options) =>
                    options
                        .UseNpgsql(proof.Lane)
                        .UseRls<AccountsLane>(provider)
                        .UseRlsLane<AccountsLane>(provider),
                TenantContext.Tenantless(),
                registerTenantRls: true
            )
        )
        {
            var failure = Assert.Throws<InvalidOperationException>(() => rlsFirst.Database);
            Assert.Contains(
                "either UseRls or UseRlsLane",
                failure.Message,
                StringComparison.Ordinal
            );
        }

        await using var laneFirst = new LaneOperation<AccountsLane>(
            (provider, options) =>
                options
                    .UseNpgsql(proof.Lane)
                    .UseRlsLane<AccountsLane>(provider)
                    .UseRls<AccountsLane>(provider),
            TenantContext.Tenantless(),
            registerTenantRls: true
        );
        var late = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            laneFirst.Database.Accounts.CountAsync(Token)
        );
        Assert.Contains("either UseRls or UseRlsLane", late.Message, StringComparison.Ordinal);
    }

    // A connection the caller opened produces no open callback, so the lane hasn't verified it
    // until the lane begins a transaction on it.
    [Fact]
    public async Task ACallerOpenedConnectionNeedsALaneBegunTransaction()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using var connection = new NpgsqlConnection(proof.Lane);
        await connection.OpenAsync(Token);
        await using var lane = new LaneOperation<AccountsLane>(
            (provider, options) => options.UseNpgsql(connection).UseRlsLane<AccountsLane>(provider),
            TenantContext.Tenantless()
        );
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lane.Database.Accounts.CountAsync(Token)
        );
        Assert.Contains(
            "the exempt role was not verified on this connection",
            failure.Message,
            StringComparison.Ordinal
        );

        await using (
            IDbContextTransaction transaction = await lane.Database.Database.BeginTransactionAsync(
                Token
            )
        )
        {
            Assert.Equal(2, await lane.Database.Accounts.CountAsync(Token));
            await transaction.CommitAsync(Token);
        }

        // Closing the connection outside EF ends the record; reopening it outside EF doesn't
        // verify it again.
        await connection.CloseAsync();
        await connection.OpenAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lane.Database.Accounts.CountAsync(Token)
        );
    }

    // The open verified this connection; a transaction check that fails later withdraws that
    // record, so the still-open connection can't run commands on the earlier verification.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedTransactionCheckWithdrawsTheOpenConnectionsVerification(bool async)
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using var lane = Lane(proof.Lane);
        await lane.Database.Database.OpenConnectionAsync(Token);
        Assert.Equal(2, await lane.Database.Accounts.CountAsync(Token));

        await proof.Database.AdminSqlAsync(
            $"REVOKE {AccountsDatabase.LaneRole} FROM \"{proof.LaneLogin}\"",
            Token
        );
        var failure = async
            ? await Assert.ThrowsAsync<InvalidOperationException>(() =>
                lane.Database.Database.BeginTransactionAsync(Token)
            )
            : Assert.Throws<InvalidOperationException>(() =>
                lane.Database.Database.BeginTransaction()
            );
        Assert.Contains(
            "does not hold the privileges of exempt role",
            failure.Message,
            StringComparison.Ordinal
        );
        Assert.Null(lane.Database.Database.CurrentTransaction);
        Assert.Equal(ConnectionState.Open, lane.Database.Database.GetDbConnection().State);

        var command = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lane.Database.Accounts.CountAsync(Token)
        );
        Assert.Contains(
            "the exempt role was not verified on this connection",
            command.Message,
            StringComparison.Ordinal
        );
    }

    private static LaneOperation<AccountsLane> Lane(string connection) =>
        LaneOperation<AccountsLane>.Create(connection, TenantContext.Tenantless());

    private static AccountsDatabase Model(LaneProof proof) =>
        new(
            new DbContextOptionsBuilder<AccountsDatabase>().UseNpgsql(proof.Database.Admin).Options,
            new TenantContextAccessor()
        );

    private static string LaneFailure(params string[] violations) =>
        "PostgreSQL row security lane verification failed:"
        + string.Concat(violations.Select(violation => "\n- " + violation));

    private static string Exempt(string definition) => $"""
        DROP POLICY gloaming_tenant_exempt ON {Accounts};
        CREATE POLICY gloaming_tenant_exempt ON {Accounts} {definition};
        """;

    // A lane whose model selects a policy-only table.
    private sealed class PolicyLane(DbContextOptions<PolicyLane> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            Account.Map(modelBuilder).WithRlsPolicy(nameof(Account.TenantId));
    }
}
