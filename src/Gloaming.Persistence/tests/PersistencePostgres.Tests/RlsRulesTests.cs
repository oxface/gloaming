using Gloaming.Persistence.EntityFrameworkCore.Postgres;

namespace Gloaming.Persistence.Postgres.Tests;

// The verifier's rules over facts stated here, so no database. InventoryTests and LaneTests prove
// that the verifier reads the facts from one.
public sealed class RlsRulesTests
{
    private const string Setting = "consumer.tenant_id";
    private const string Audit = "workspace.ledger_audit";
    private const string Lane = "accounts_lane";
    private const string Predicate = "(expected)";
    private const string Shape =
        "the text predicate on column tenant_key for setting 'consumer.tenant_id'";

    private static readonly RlsFacts.Login Runtime = new(
        CurrentUser: "runtime",
        AuthenticatedUser: "runtime",
        Setting: Setting,
        HasSettingBaseline: false,
        Database: "proof",
        DatabaseOwner: "postgres",
        OwnsDatabase: false,
        IsMemberOfDatabaseOwner: false,
        PrivilegedReasons: [],
        ExemptReasons: []
    );

    private static readonly RlsFacts.Policy Tenant = new(
        Name: "gloaming_tenant",
        IsPermissive: true,
        IsPermissiveForAll: true,
        IsPermissiveForAllToPublic: true,
        Roles: ["PUBLIC"],
        Using: Predicate,
        WithCheck: Predicate,
        HasUnexpectedOperator: false
    );

    private static readonly RlsFacts.Policy Exempt = Tenant with
    {
        Name = "gloaming_tenant_exempt",
        IsPermissiveForAllToPublic = false,
        Roles = [Lane],
        Using = "true",
        WithCheck = "true",
    };

    private static readonly RlsFacts.Column TextColumn = new(true, "text", "text", null);

    private static readonly Dictionary<
        string,
        (Func<RlsFacts.Login, RlsFacts.Login> Arrange, string Violation)
    > LoginRules = new()
    {
        ["switched session"] = (
            login => login with { AuthenticatedUser = "Deployer" },
            "role runtime: the session authenticated as \"Deployer\" and switched to it; remove the SET ROLE or SET SESSION AUTHORIZATION, or reset the pooled connection."
        ),
        ["privileged attribute or role"] = (
            login => login with { PrivilegedReasons = ["has BYPASSRLS"] },
            "role runtime: has BYPASSRLS."
        ),
        ["exempt role"] = (
            login => login with { ExemptReasons = ["is a member of exempt role accounts_lane"] },
            "role runtime: is a member of exempt role accounts_lane."
        ),
        // An owner is also a member of its own role; ownership is what gets reported.
        ["database owner"] = (
            login => login with { OwnsDatabase = true, IsMemberOfDatabaseOwner = true },
            "role runtime: owns database proof."
        ),
        ["member of the database owner"] = (
            login => login with { IsMemberOfDatabaseOwner = true },
            "role runtime: is a member of the owner role postgres of database proof."
        ),
        ["setting baseline"] = (
            login => login with { HasSettingBaseline = true },
            "role runtime: setting 'consumer.tenant_id' has a non-empty baseline."
        ),
    };

    private static readonly Dictionary<
        string,
        (Func<RlsFacts.Relation, RlsFacts.Relation> Arrange, string Violation)
    > CatalogRules = new()
    {
        ["RLS not enabled"] = (
            relation => relation with { IsRlsEnabled = false },
            $"{Audit}: ROW LEVEL SECURITY is not enabled."
        ),
        ["RLS not forced"] = (
            relation => relation with { IsRlsForced = false },
            $"{Audit}: FORCE ROW LEVEL SECURITY is not set."
        ),
        ["table owner"] = (
            relation => relation with { IsOwnedByLogin = true },
            $"{Audit}: runtime role runtime owns it or is a member of its owner."
        ),
        ["ungoverned privileges"] = (
            relation => relation with { UngovernedPrivileges = ["TRUNCATE", "TRIGGER"] },
            $"{Audit}: runtime role runtime holds TRUNCATE, TRIGGER, which row security does not govern."
        ),
        // Ownership fails without CREATE: an owner can grant it back.
        ["schema owner"] = (
            relation => relation with { OwnsSchema = true, IsMemberOfSchemaOwner = true },
            "role runtime: owns schema workspace."
        ),
        ["member of the schema owner"] = (
            relation => relation with { IsMemberOfSchemaOwner = true },
            "role runtime: is a member of the owner role postgres of schema workspace."
        ),
        ["CREATE on the schema"] = (
            relation => relation with { HasCreateOnSchema = true },
            "role runtime: has CREATE on schema workspace."
        ),
    };

    private static readonly Dictionary<
        string,
        (Func<RlsFacts.Policy, RlsFacts.Policy[]> Arrange, string[] Violations)
    > PolicyRules = new()
    {
        ["not for all to public"] = (
            tenant => [tenant with { IsPermissiveForAllToPublic = false }],
            [$"{Audit}: policy gloaming_tenant must be permissive FOR ALL TO PUBLIC."]
        ),
        ["unexpected operator"] = (
            tenant => [tenant with { HasUnexpectedOperator = true }],
            [$"{Audit}: policy gloaming_tenant depends on an unexpected operator."]
        ),
        ["missing"] = (_ => [], [$"{Audit}: policy gloaming_tenant is missing."]),
        ["other USING"] = (
            tenant => [tenant with { Using = "true" }],
            [$"{Audit}: policy gloaming_tenant USING true is not {Shape}."]
        ),
        ["no WITH CHECK"] = (
            tenant => [tenant with { WithCheck = null }],
            [$"{Audit}: policy gloaming_tenant WITH CHECK (none) is not {Shape}."]
        ),
        ["extra permissive policy"] = (
            tenant => [tenant, tenant with { Name = "Wide" }],
            [$"{Audit}: extra permissive policy \"Wide\" widens access."]
        ),
        // The lane's policy name is no exemption on a table whose model declares no lane.
        ["exempt name without a lane"] = (
            tenant => [tenant, Exempt],
            [$"{Audit}: extra permissive policy gloaming_tenant_exempt widens access."]
        ),
    };

    private static readonly Dictionary<
        string,
        (Func<RlsFacts.Policy, RlsFacts.Policy[]> Arrange, string[] Violations)
    > ExemptRules = new()
    {
        ["missing"] = (_ => [], [$"{Audit}: policy gloaming_tenant_exempt is missing."]),
        ["other roles"] = (
            exempt => [exempt with { Roles = ["PUBLIC", "Other"] }],
            [
                $"{Audit}: policy gloaming_tenant_exempt must be permissive FOR ALL TO accounts_lane; it is for \"Other\", PUBLIC.",
            ]
        ),
        ["not for all"] = (
            exempt => [exempt with { IsPermissiveForAll = false }],
            [
                $"{Audit}: policy gloaming_tenant_exempt must be permissive FOR ALL TO accounts_lane; it is for accounts_lane.",
            ]
        ),
        ["unexpected operator"] = (
            exempt => [exempt with { HasUnexpectedOperator = true }],
            [$"{Audit}: policy gloaming_tenant_exempt depends on an unexpected operator."]
        ),
        ["conditional USING"] = (
            exempt => [exempt with { Using = "(tenant_key IS NOT NULL)" }],
            [
                $"{Audit}: policy gloaming_tenant_exempt USING (tenant_key IS NOT NULL) is not the unconditional exempt clause.",
            ]
        ),
        ["no WITH CHECK"] = (
            exempt => [exempt with { WithCheck = null }],
            [
                $"{Audit}: policy gloaming_tenant_exempt WITH CHECK (none) is not the unconditional exempt clause.",
            ]
        ),
    };

    public static TheoryData<string> LoginFaults => [.. LoginRules.Keys];

    public static TheoryData<string> CatalogFaults => [.. CatalogRules.Keys];

    public static TheoryData<string> PolicyFaults => [.. PolicyRules.Keys];

    public static TheoryData<string> ExemptFaults => [.. ExemptRules.Keys];

    [Fact]
    public void Facts_WithoutAFault_PassAndReportTheTable()
    {
        var (violations, verified) = RlsRules.Apply(Facts(LaneTable(Exempt)));

        Assert.Empty(violations);
        var table = Assert.Single(verified);
        Assert.Equal((Audit, "tenant_key", Setting), (table.Table, table.Column, table.Setting));
        Assert.Empty(table.RestrictivePolicies);
        Assert.Equal([Lane], table.ExemptRoles);
    }

    [Theory]
    [MemberData(nameof(LoginFaults))]
    public void Login_WithAFault_IsRefusedByItsRule(string fault)
    {
        var (arrange, violation) = LoginRules[fault];

        Assert.Equal([violation], Violations(new(arrange(Runtime), [Table()])));
    }

    [Theory]
    [MemberData(nameof(CatalogFaults))]
    public void Table_WithACatalogFault_IsRefusedByItsRule(string fault)
    {
        var (arrange, violation) = CatalogRules[fault];
        var table = Table();

        Assert.Equal(
            [violation],
            Violations(Facts(table with { Relation = arrange(table.Relation!) }))
        );
    }

    // Each relation also has faults that the rules would report, had they not stopped.
    [Theory]
    [InlineData("absent", "table not found.")]
    [InlineData("not a table", "the resolved relation is not a table.")]
    [InlineData(
        "in a tree",
        "partitioned tables, partitions and inheritance parents or children are unsupported for tenant row security."
    )]
    public void Relation_ThatCannotBeChecked_IsRefusedWithoutFurtherChecks(
        string shape,
        string violation
    )
    {
        var table = Table();
        var faulty = table.Relation! with
        {
            IsRlsEnabled = false,
            Policies = [Tenant with { Using = "true" }],
        };
        var (violations, verified) = RlsRules.Apply(
            Facts(
                table with
                {
                    Relation = shape switch
                    {
                        "absent" => null,
                        "not a table" => faulty with { IsTable = false },
                        _ => faulty with { IsInHierarchy = true },
                    },
                }
            )
        );

        Assert.Equal([$"{Audit}: {violation}"], violations);
        Assert.Empty(verified);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("uuid")]
    [InlineData("character varying")]
    [InlineData("character varying(200)")]
    public void PolicyColumn_OfADeclaredSupportedType_IsAccepted(string declared) =>
        Assert.Empty(Violations(Facts(WithColumn(new(true, "text", declared, null)))));

    [Theory]
    [InlineData(false, false, "text", "text or character varying")]
    [InlineData(true, false, "uuid", "uuid")]
    // No database produces these: the query admits no such type. Each case guards one part of the
    // check on the text that goes into the probe's DDL.
    [InlineData(false, true, "text; DROP TABLE (20)", "text or character varying")]
    [InlineData(false, true, "character varying()", "text or character varying")]
    [InlineData(false, true, "character varying(2a)", "text or character varying")]
    [InlineData(false, true, "character varying(20", "text or character varying")]
    public void PolicyColumn_OfAnUnsupportedType_IsRefusedAndNotCompared(
        bool uuidDeclared,
        bool hasExpectedType,
        string declared,
        string named
    )
    {
        var table = WithColumn(new(hasExpectedType, "bpchar", declared, null));
        var type = uuidDeclared ? TenantColumnType.Uuid : TenantColumnType.Text;
        table = table with { Target = table.Target with { ColumnType = type } };

        Assert.Null(RlsRules.ComparablePolicy(table));
        Assert.Equal(
            [$"{Audit}: policy column tenant_key has unexpected type bpchar; expected {named}."],
            Violations(Facts(table))
        );
    }

    [Fact]
    public void PolicyColumn_ThatIsMissing_IsRefusedAndNotCompared()
    {
        var table = WithColumn(null);

        Assert.Null(RlsRules.ComparablePolicy(table));
        Assert.Equal([$"{Audit}: policy column tenant_key is missing."], Violations(Facts(table)));
    }

    [Theory]
    [MemberData(nameof(PolicyFaults))]
    public void TenantPolicy_WithAFault_IsRefusedByItsRule(string fault)
    {
        var (arrange, violations) = PolicyRules[fault];
        var table = Table();

        Assert.Equal(
            violations,
            Violations(
                Facts(table with { Relation = table.Relation! with { Policies = arrange(Tenant) } })
            )
        );
    }

    [Theory]
    [MemberData(nameof(ExemptFaults))]
    public void ExemptPolicy_DifferingFromTheModel_IsRefusedByItsRule(string fault)
    {
        var (arrange, violations) = ExemptRules[fault];

        Assert.Equal(violations, Violations(Facts(LaneTable(arrange(Exempt)))));
    }

    [Fact]
    public void RestrictivePolicy_BesideTheTenantPolicy_IsReportedWithoutFailing()
    {
        var table = Table();
        var narrow = Tenant with { Name = "narrow", IsPermissive = false };

        var (violations, verified) = RlsRules.Apply(
            Facts(table with { Relation = table.Relation! with { Policies = [Tenant, narrow] } })
        );

        Assert.Empty(violations);
        Assert.Equal(["narrow"], Assert.Single(verified).RestrictivePolicies);
    }

    // The exempt clauses are compared along with the tenant policy's, which has to exist.
    [Fact]
    public void ExemptPolicy_WithoutATenantPolicy_HasNoClausesCompared()
    {
        var table = LaneTable(Exempt with { Using = "false" });
        table = table with
        {
            Relation = table.Relation! with { Policies = [table.Relation.Policies[1]] },
        };

        Assert.Equal([$"{Audit}: policy gloaming_tenant is missing."], Violations(Facts(table)));
    }

    [Theory]
    [InlineData(null, "true", "no policy")]
    [InlineData(Predicate, null, "no exempt policy")]
    public void Rendering_ThatReturnedNoPolicy_FailsVerification(
        string? predicate,
        string? exempt,
        string missing
    )
    {
        var table = LaneTable(Exempt) with { Expected = new(predicate, exempt) };

        var failure = Assert.Throws<InvalidOperationException>(() => RlsRules.Apply(Facts(table)));

        Assert.Equal(
            $"PostgreSQL tenant row security verification failed: the probe for {Audit} returned {missing}.",
            failure.Message
        );
    }

    // The login's faults come first, then each table's catalog faults in the model's order, then
    // the predicates. A fault of the login or a schema is found per table and reported once.
    [Fact]
    public void Faults_OfTheLoginAndSeveralTables_AreReportedInRuleOrderOnce()
    {
        var first = Table();
        first = first with
        {
            Relation = first.Relation! with
            {
                HasCreateOnSchema = true,
                Policies = [Tenant with { Using = "true" }],
            },
        };
        var second = first with
        {
            Target = first.Target with { Table = "Second" },
            Relation = first.Relation with { IsRlsForced = false },
        };

        Assert.Equal(
            [
                "role runtime: setting 'consumer.tenant_id' has a non-empty baseline.",
                "role runtime: has CREATE on schema workspace.",
                "workspace.\"Second\": FORCE ROW LEVEL SECURITY is not set.",
                $"{Audit}: policy gloaming_tenant USING true is not {Shape}.",
                $"workspace.\"Second\": policy gloaming_tenant USING true is not {Shape}.",
            ],
            Violations(new(Runtime with { HasSettingBaseline = true }, [first, second]))
        );
    }

    private static RlsFacts Facts(RlsFacts.Table table) => new(Runtime, [table]);

    private static IReadOnlyList<string> Violations(RlsFacts facts) =>
        RlsRules.Apply(facts).Violations;

    // A deployed text-policy table without a fault, and the rendering of its expected policy.
    private static RlsFacts.Table Table() =>
        new(
            new(
                "workspace",
                "ledger_audit",
                "tenant_key",
                Setting,
                TenantColumnType.Text,
                [],
                "LedgerAudit"
            ),
            new(
                Schema: "workspace",
                IsTable: true,
                IsInHierarchy: false,
                IsRlsEnabled: true,
                IsRlsForced: true,
                IsOwnedByLogin: false,
                UngovernedPrivileges: [],
                SchemaOwner: "postgres",
                OwnsSchema: false,
                IsMemberOfSchemaOwner: false,
                HasCreateOnSchema: false,
                Column: TextColumn,
                Policies: [Tenant]
            )
        )
        {
            Expected = new(Predicate, null),
        };

    private static RlsFacts.Table WithColumn(RlsFacts.Column? column)
    {
        var table = Table();
        return table with { Relation = table.Relation! with { Column = column } };
    }

    // The same table with a lane: the model declares an exempt role and `exempt` is deployed
    // beside the tenant policy.
    private static RlsFacts.Table LaneTable(params RlsFacts.Policy[] exempt)
    {
        var table = Table();
        return table with
        {
            Target = table.Target with { ExemptRoles = [Lane] },
            Relation = table.Relation! with { Policies = [Tenant, .. exempt] },
            Expected = new(Predicate, "true"),
        };
    }
}
