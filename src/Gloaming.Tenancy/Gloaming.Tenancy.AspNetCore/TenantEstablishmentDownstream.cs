namespace Gloaming.Tenancy.AspNetCore;

/// <summary>Request feature present while the pipeline downstream of tenant establishment runs.</summary>
internal sealed class TenantEstablishmentDownstream
{
    internal static readonly TenantEstablishmentDownstream Instance = new();

    private TenantEstablishmentDownstream() { }
}
