using Microsoft.EntityFrameworkCore;

namespace Gloaming.Auditing.TestSupport;

public sealed class BareDatabase(DbContextOptions<BareDatabase> options) : DbContext(options);
