using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.StorageBehaviour;

// One call of a storage package's registration method, and the names of the tables it takes.
public sealed record StorageRegistration(
    string Method,
    Action<IServiceCollection> Register,
    params string[] Tables
);
