namespace Gloaming.EventReactions.EntityFrameworkCore;

// On Microsoft's container a singleton's factory receives the root provider itself, so a save can
// tell that provider from a scope by reference.
internal sealed record RootServiceProvider(IServiceProvider Provider);
