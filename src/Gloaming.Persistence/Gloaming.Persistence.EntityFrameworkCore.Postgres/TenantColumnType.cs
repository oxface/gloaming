namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

/// <summary>PostgreSQL type of the ownership column compared by a tenant row security policy.</summary>
public enum TenantColumnType
{
    /// <summary>The default: <c>text</c> or <c>character varying</c>, compared exactly with
    /// <c>COLLATE "C"</c>.</summary>
    Text = 0,

    /// <summary><c>uuid</c>, compared with the setting cast to <c>uuid</c>.</summary>
    Uuid = 1,
}
