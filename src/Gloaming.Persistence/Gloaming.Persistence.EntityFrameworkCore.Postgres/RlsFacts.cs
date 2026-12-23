namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

// What the verifier reads from the database, and all that its rules see. Names are PostgreSQL's
// own, unquoted; policies are in name order, and tables in the order the model selects them.
internal sealed record RlsFacts(RlsFacts.Login Runtime, IReadOnlyList<RlsFacts.Table> Tables)
{
    // The login the verifier connected with. The two reason lists are worded by the query.
    internal sealed record Login(
        string CurrentUser,
        string AuthenticatedUser,
        string Setting,
        bool HasSettingBaseline,
        string Database,
        string DatabaseOwner,
        bool OwnsDatabase,
        bool IsMemberOfDatabaseOwner,
        IReadOnlyList<string> PrivilegedReasons,
        IReadOnlyList<string> ExemptReasons
    );

    // One table the model selects. Relation is null when PostgreSQL has no such relation. Expected
    // is null for a table without a policy to compare.
    internal sealed record Table(
        TenantRowSecurityExtensions.PolicyTarget Target,
        Relation? Relation
    )
    {
        internal Rendering? Expected { get; init; }
    }

    // The relation a selected table resolved to. Column is null when the policy column is missing.
    internal sealed record Relation(
        string Schema,
        bool IsTable,
        bool IsInHierarchy,
        bool IsRlsEnabled,
        bool IsRlsForced,
        bool IsOwnedByLogin,
        IReadOnlyList<string> UngovernedPrivileges,
        string SchemaOwner,
        bool OwnsSchema,
        bool IsMemberOfSchemaOwner,
        bool HasCreateOnSchema,
        Column? Column,
        IReadOnlyList<Policy> Policies
    );

    // HasExpectedType compares the column's type with the one the model declares. Type is its name
    // without a modifier, for messages; DeclaredType and the quoted Collation go into the probe.
    internal sealed record Column(
        bool HasExpectedType,
        string Type,
        string DeclaredType,
        string? Collation
    );

    internal sealed record Policy(
        string Name,
        bool IsPermissive,
        bool IsPermissiveForAll,
        bool IsPermissiveForAllToPublic,
        IReadOnlyList<string> Roles,
        string? Using,
        string? WithCheck,
        bool HasUnexpectedOperator
    );

    // How PostgreSQL deparses the policies ApplyAsync deploys, on a copy of the policy column.
    internal sealed record Rendering(string? Predicate, string? Exempt);
}
