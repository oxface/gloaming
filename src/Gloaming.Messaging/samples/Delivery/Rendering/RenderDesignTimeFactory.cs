using Microsoft.EntityFrameworkCore.Design;

namespace Gloaming.Samples.Messaging.Rendering;

public sealed class RenderDesignTimeFactory : IDesignTimeDbContextFactory<RenderDbContext>
{
    public RenderDbContext CreateDbContext(string[] args) =>
        RenderDbContext.Create("Host=localhost;Database=not-opened;Username=not-used");
}
