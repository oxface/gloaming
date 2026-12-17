using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.Worker.Broker;

// Delivery scans cross tenant boundaries. This context maps nothing and has no tenant accessor: it
// only opens the dispatch login's connection through EF and keys the dispatcher's registration.
// Its separate database login limits it to reading envelopes and updating delivery state.
public sealed class SalesOutboxDbContext(DbContextOptions<SalesOutboxDbContext> options)
    : DbContext(options);
