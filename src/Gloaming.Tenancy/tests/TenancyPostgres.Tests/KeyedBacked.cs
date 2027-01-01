namespace Gloaming.Tenancy.Postgres.Tests;

// EF takes the null of the field, and not Guid.Empty, for a value that was not set.
internal sealed class KeyedBacked
{
    private Guid? _tenantId;

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TenantId
    {
        get => _tenantId ?? Guid.Empty;
        set => _tenantId = value;
    }
}
