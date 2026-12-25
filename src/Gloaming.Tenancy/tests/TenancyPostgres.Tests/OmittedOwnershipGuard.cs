using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Tenancy.Postgres.Tests;

// A deliberately faulty consumer's ownership registration: it satisfies the model's requirement
// and checks nothing, to prove PostgreSQL or the RLS adapter rejects writes without the EF guard.
internal sealed class OmittedOwnershipGuard<TContext> : ISaveCapability<TContext>
    where TContext : DbContext
{
    public string Key => "tenant-ownership";

    public SaveCapabilityPhase Phase => SaveCapabilityPhase.Validate;

    public void Run(TContext context) { }
}
