using Microsoft.EntityFrameworkCore;

namespace Gloaming.ContextCompositionTests;

// The dispatcher's lane context and store key. It maps nothing: the dispatcher reads and writes
// the outbox with ADO.NET, so the context supplies only the lane login's connection.
internal sealed class DispatchLane(DbContextOptions<DispatchLane> options) : DbContext(options);
