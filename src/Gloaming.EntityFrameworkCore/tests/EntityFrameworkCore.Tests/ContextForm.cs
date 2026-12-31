namespace Gloaming.EntityFrameworkCore.Tests;

/// <summary>How EF's dependency injection builds a context.</summary>
public enum ContextForm
{
    Context = 1,
    Factory = 2,
    PooledContext = 3,
    PooledFactory = 4,
}
