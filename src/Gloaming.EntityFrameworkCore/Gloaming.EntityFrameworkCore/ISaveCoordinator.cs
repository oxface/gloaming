using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore;

// The save coordinator without its context type, to find it among a context's interceptors.
internal interface ISaveCoordinator
{
    // Selects as a save of the context does, without running a capability, and returns one line for
    // each declared capability without a registration. It throws what a save throws for a context
    // of another type and for a capability with an invalid key or phase.
    IReadOnlyList<string> FindMissing(DbContext context);
}
