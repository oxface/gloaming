using Microsoft.EntityFrameworkCore;

namespace Gloaming.Tenancy.Postgres.Tests;

// No selected entity: UseRls installs the interceptor, but the context performs no tenant setup.
internal sealed class PlainDatabase(DbContextOptions<PlainDatabase> options) : DbContext(options);
