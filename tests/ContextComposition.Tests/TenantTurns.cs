using Gloaming.Tenancy;

namespace Gloaming.ContextCompositionTests;

// The tenants that one worker serves, one for each processing step, over and over.
internal sealed class TenantTurns(params string[] tenants)
{
    private int _taken;

    internal TenantId Next() => new(tenants[_taken++ % tenants.Length]);
}
