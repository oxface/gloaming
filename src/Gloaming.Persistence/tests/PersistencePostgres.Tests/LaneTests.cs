using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Tenancy;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Persistence.Postgres.Tests;

// Tenantless lanes with exempt-role policies (ADR 0041). The lane context and its separate
// login read and write across tenants, and the lane verifier certifies that login at
// deployment; the ordinary runtime login stays tenant-scoped, can't assume the lane role, and
// fails verification once it becomes a member of it.
public sealed class LaneTests(PostgreSqlFixture postgres)
{
    private const string Accounts = "workspace.accounts";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RowsOfEveryTenant_ThroughTheLanesOwnContextAndLogin_AreReadAndWritten()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        // The deployment check the host runs with the lane's connection string.
        await TenantRowSecurityInventory.VerifyLaneAsync(
            proof.Lane,
            AccountsDatabase.LaneRole,
            Token
        );
        await using (var lane = new LaneOperation(proof.Lane))
        {
            Assert.Equal(
                ["Alpha", "Beta"],
                await lane
                    .Database.Accounts.OrderBy(row => row.Name)
                    .Select(row => row.Name)
                    .ToArrayAsync(Token)
            );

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

            // In a transaction it can transfer ownership.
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

    [Fact]
    public async Task RuntimeLogin_AssumingTheLaneRoleOrLogin_IsDenied()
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
    public async Task RuntimeLogin_MadeAMemberOfAnExemptRole_FailsVerification(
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
        Assert.Equal(
            [$"role {proof.Role}: is a member of exempt role {AccountsDatabase.LaneRole}."],
            await ProofDatabase.ViolationsAsync(model, proof.Runtime, Token)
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
    public async Task ExemptRole_UsedAsTheRuntimeLogin_FailsVerification()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        string password = Guid.NewGuid().ToString("N");
        await proof.Database.AdminSqlAsync(
            $"ALTER ROLE {AccountsDatabase.LaneRole} LOGIN PASSWORD '{password}'",
            Token
        );
        string login = new NpgsqlConnectionStringBuilder(proof.Runtime)
        {
            Username = AccountsDatabase.LaneRole,
            Password = password,
            Pooling = false,
        }.ConnectionString;
        await using var model = Model(proof);

        Assert.Equal(
            [$"role {AccountsDatabase.LaneRole}: is exempt role {AccountsDatabase.LaneRole}."],
            await ProofDatabase.ViolationsAsync(model, login, Token)
        );
    }

    // What the rules use of the lane's policy, as read: its command, roles, clauses and
    // neighbours. RlsRulesTests proves the rules themselves.
    public static TheoryData<string, string[]> ExemptFaults =>
        new()
        {
            {
                Exempt("FOR SELECT TO {lane} USING (tenant_id IS NOT NULL)"),
                [
                    $"{Accounts}: policy gloaming_tenant_exempt must be permissive FOR ALL TO {{lane}}; it is for {{lane}}.",
                    $"{Accounts}: policy gloaming_tenant_exempt USING (tenant_id IS NOT NULL) is not the unconditional exempt clause.",
                    $"{Accounts}: policy gloaming_tenant_exempt WITH CHECK (none) is not the unconditional exempt clause.",
                ]
            },
            {
                $$"""
                CREATE ROLE {role}_other NOLOGIN;
                {{Exempt("FOR ALL TO {lane}, {role}_other USING (true) WITH CHECK (true)")}}
                CREATE POLICY wide ON {{Accounts}} TO {lane} USING (true);
                """,
                [
                    $"{Accounts}: policy gloaming_tenant_exempt must be permissive FOR ALL TO {{lane}}; it is for {{lane}}, {{role}}_other.",
                    $"{Accounts}: extra permissive policy wide widens access.",
                ]
            },
            {
                Exempt("AS RESTRICTIVE FOR ALL TO {lane} USING (true) WITH CHECK (true)"),
                [
                    $"{Accounts}: policy gloaming_tenant_exempt must be permissive FOR ALL TO {{lane}}; it is for {{lane}}.",
                ]
            },
        };

    [Theory]
    [MemberData(nameof(ExemptFaults))]
    public async Task ExemptTablePolicies_DifferingFromTheModel_FailVerification(
        string fault,
        string[] expected
    )
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await proof.Database.AdminSqlAsync(
            fault
                .Replace("{lane}", AccountsDatabase.LaneRole, StringComparison.Ordinal)
                .Replace("{role}", proof.Role, StringComparison.Ordinal),
            Token
        );
        await using var model = Model(proof);
        Assert.Equal(
            expected.Select(violation =>
                violation
                    .Replace("{lane}", AccountsDatabase.LaneRole, StringComparison.Ordinal)
                    .Replace("{role}", proof.Role, StringComparison.Ordinal)
            ),
            await ProofDatabase.ViolationsAsync(model, proof.Runtime, Token)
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
                "REVOKE {lane} FROM {login}; GRANT {lane} TO {login} WITH INHERIT FALSE",
                [NotHeld]
            },
            { "REVOKE {lane} FROM {login}", [NotHeld] },
            // Every violation is reported, not only the first.
            {
                "ALTER ROLE {login} BYPASSRLS; REVOKE {lane} FROM {login}",
                ["role {login}: has BYPASSRLS, which bypasses row security.", NotHeld]
            },
        };

    private const string NotHeld =
        "role {login}: does not hold the privileges of exempt role {lane}; grant the role to the lane login with INHERIT.";

    [Theory]
    [MemberData(nameof(LaneLoginFaults))]
    public async Task LaneLogin_NotDependingOnTheExemptPolicy_FailsLaneVerification(
        string fault,
        string[] expected
    )
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await proof.Database.AdminSqlAsync(
            fault
                .Replace("{lane}", AccountsDatabase.LaneRole, StringComparison.Ordinal)
                .Replace("{login}", $"\"{proof.LaneLogin}\"", StringComparison.Ordinal),
            Token
        );
        Assert.Equal(
            expected.Select(violation =>
                violation
                    .Replace("{lane}", AccountsDatabase.LaneRole, StringComparison.Ordinal)
                    .Replace("{login}", proof.LaneLogin, StringComparison.Ordinal)
            ),
            await LaneViolationsAsync(proof.Lane, AccountsDatabase.LaneRole)
        );
    }

    // The misconfiguration the deployment check exists for: a lane bound to the ordinary runtime
    // login, which isn't a member of the exempt role. Nothing checks the login at runtime, so
    // such a lane fails closed but quietly: it reads no rows and its writes fail the tenant
    // policy.
    [Fact]
    public async Task RuntimeLogin_VerifiedAsTheLaneLogin_IsRejected()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        Assert.Equal(
            [
                NotHeld
                    .Replace("{lane}", AccountsDatabase.LaneRole, StringComparison.Ordinal)
                    .Replace("{login}", proof.Role, StringComparison.Ordinal),
            ],
            await LaneViolationsAsync(proof.Runtime, AccountsDatabase.LaneRole)
        );

        await using var lane = new LaneOperation(proof.Runtime);
        Assert.Equal(0, await lane.Database.Accounts.CountAsync(Token));
        lane.Database.Accounts.Add(
            new Account
            {
                Id = Guid.NewGuid(),
                TenantId = AccountsDatabase.Alpha,
                Name = "Rejected",
            }
        );
        var write = await Assert.ThrowsAsync<DbUpdateException>(() =>
            lane.Database.SaveChangesAsync(Token)
        );
        Assert.Equal(
            PostgresErrorCodes.InsufficientPrivilege,
            Assert.IsType<PostgresException>(write.InnerException).SqlState
        );
        Assert.Equal("Alpha,Beta", await proof.AdminNamesAsync(Token));
    }

    [Fact]
    public async Task ExemptRole_ThatDoesNotExist_FailsLaneVerification()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        Assert.Equal(
            ["exempt role missing_lane does not exist."],
            await LaneViolationsAsync(proof.Lane, "missing_lane")
        );

        // The refusal names what every violation is about, not only the first: the login, then
        // the role.
        await proof.Database.AdminSqlAsync($"ALTER ROLE \"{proof.LaneLogin}\" BYPASSRLS", Token);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyLaneAsync(proof.Lane, "missing_lane", Token)
        );
        Assert.Contains(proof.LaneLogin, failure.Message, StringComparison.Ordinal);
        Assert.Contains("missing_lane", failure.Message, StringComparison.Ordinal);
    }

    // The lane string pools one connection: the second check needs the first one's closed and
    // the data source still alive.
    [Fact]
    public async Task RlsLaneVerification_ThroughADataSource_ReportsWhatTheConnectionStringReports()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await using var dataSource = NpgsqlDataSource.Create(proof.Lane);
        await TenantRowSecurityInventory.VerifyLaneAsync(
            dataSource,
            AccountsDatabase.LaneRole,
            Token
        );

        // Two violations, so a report that lost one would differ.
        await proof.Database.AdminSqlAsync(
            $"""
            REVOKE {AccountsDatabase.LaneRole} FROM "{proof.LaneLogin}";
            ALTER ROLE "{proof.LaneLogin}" BYPASSRLS;
            """,
            Token
        );
        var byString = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyLaneAsync(proof.Lane, AccountsDatabase.LaneRole, Token)
        );
        var byDataSource = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TenantRowSecurityInventory.VerifyLaneAsync(dataSource, AccountsDatabase.LaneRole, Token)
        );
        Assert.Contains(proof.LaneLogin, byString.Message, StringComparison.Ordinal);
        Assert.Contains(proof.LaneLogin, byDataSource.Message, StringComparison.Ordinal);
        Assert.Equal(byString.Message, byDataSource.Message);
    }

    // A pool that doesn't reset a returned connection hands it on as earlier code left it. The
    // lane login may switch to the exempt role but doesn't inherit it. SET SESSION
    // AUTHORIZATION, which only a superuser can issue, moves session_user with current_user.
    // A temporary table named like the view that tells the login apart must not stand in for it.
    [Fact]
    public async Task RlsVerification_OnAReusedSessionThatSwitchedUser_Refuses()
    {
        await using var proof = await LaneProof.CreateAsync(postgres, Token);
        await proof.Database.AdminSqlAsync(
            $"GRANT {AccountsDatabase.LaneRole} TO \"{proof.LaneLogin}\" WITH INHERIT FALSE",
            Token
        );
        await using var lane = KeptSession(proof.Lane);
        await using var superuser = KeptSession(proof.Database.Admin);

        await LeaveAsync(lane, $"SET ROLE {AccountsDatabase.LaneRole}");
        await RefusesLaneAsync(lane);
        await LeaveAsync(superuser, $"SET SESSION AUTHORIZATION {AccountsDatabase.LaneRole}");
        await RefusesLaneAsync(superuser);

        await using var model = Model(proof);
        await LeaveAsync(superuser, $"RESET SESSION AUTHORIZATION; SET ROLE \"{proof.Role}\"");
        await RefusesAsync();
        await LeaveAsync(superuser, $"SET SESSION AUTHORIZATION \"{proof.Role}\"");
        await RefusesAsync();
        await LeaveAsync(
            superuser,
            "CREATE TEMPORARY TABLE pg_stat_activity AS SELECT pg_backend_pid() AS pid, current_user AS usename"
        );
        await RefusesAsync();

        static NpgsqlDataSource KeptSession(string connection) =>
            NpgsqlDataSource.Create(
                new NpgsqlConnectionStringBuilder(connection)
                {
                    Pooling = true,
                    MaxPoolSize = 1,
                    NoResetOnClose = true,
                }.ConnectionString
            );

        static async Task LeaveAsync(NpgsqlDataSource dataSource, string state)
        {
            await using var command = dataSource.CreateCommand(state);
            await command.ExecuteNonQueryAsync(Token);
        }

        Task RefusesLaneAsync(NpgsqlDataSource dataSource) =>
            Assert.ThrowsAsync<InvalidOperationException>(() =>
                TenantRowSecurityInventory.VerifyLaneAsync(
                    dataSource,
                    AccountsDatabase.LaneRole,
                    Token
                )
            );

        Task RefusesAsync() =>
            Assert.ThrowsAsync<InvalidOperationException>(() =>
                TenantRowSecurityInventory.VerifyAsync(model, superuser, Token)
            );
    }

    private static AccountsDatabase Model(LaneProof proof) =>
        new(
            new DbContextOptionsBuilder<AccountsDatabase>().UseNpgsql(proof.Database.Admin).Options,
            new TenantContextAccessor()
        );

    private static async Task<IReadOnlyList<string>> LaneViolationsAsync(
        string login,
        string exemptRole
    )
    {
        await using var connection = new NpgsqlConnection(login);
        await connection.OpenAsync(Token);
        return await TenantRowSecurityInventory.CheckLaneSessionAsync(
            connection,
            exemptRole,
            Token
        );
    }

    private static string Exempt(string definition) => $"""
        DROP POLICY gloaming_tenant_exempt ON {Accounts};
        CREATE POLICY gloaming_tenant_exempt ON {Accounts} {definition};
        """;
}
