using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore.Behaviour;

// Counts the coordinator's calls and can refuse a save, as a capability's guard would.
public sealed class ProbeGuard : ISaveCapability<ProbeDatabase>
{
    public int Calls { get; set; }

    public string[] Tracked { get; set; } = [];

    public bool Refuse { get; set; }

    public string Key => ProbeDatabase.Capability;

    public SaveCapabilityPhase Phase => SaveCapabilityPhase.Validate;

    public static ServiceProvider Register(ProbeGuard guard) =>
        new ServiceCollection()
            .AddSingleton<ISaveCapability<ProbeDatabase>>(guard)
            .BuildServiceProvider();

    public void Run(ProbeDatabase context)
    {
        Calls++;
        Tracked =
        [
            .. context
                .ChangeTracker.Entries<ProbeRow>()
                .Where(entry => entry.State == EntityState.Added)
                .Select(entry => entry.Entity.Name),
        ];
        if (Refuse)
            throw new ProbeRefusedException();
    }
}
