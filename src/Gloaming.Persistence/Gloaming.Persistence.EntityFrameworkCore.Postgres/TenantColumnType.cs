namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

// The policy shape for the PostgreSQL type of a policy column, from the model's type mapping.
internal enum TenantColumnType
{
    // text or character varying, compared exactly with COLLATE "C".
    Text = 1,

    // uuid, compared with the setting cast to uuid.
    Uuid = 2,
}
