using Microsoft.EntityFrameworkCore;

namespace MessagingThroughput;

internal sealed class BenchContext(DbContextOptions<BenchContext> options) : DbContext(options);
