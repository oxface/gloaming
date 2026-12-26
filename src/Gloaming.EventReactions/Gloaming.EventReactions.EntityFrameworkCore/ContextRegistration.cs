using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventReactions.EntityFrameworkCore;

internal sealed class ContextRegistration<TContext>
    where TContext : DbContext;
