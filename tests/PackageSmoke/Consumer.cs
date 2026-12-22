using System.Text.Json;
using Gloaming.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;
using Microsoft.Extensions.DependencyInjection;

namespace PackageSmoke;

// Compiled against the packed libraries, never run: the library suites prove the behaviour.
public static class Consumer
{
    public static IServiceCollection AddOutbox(IServiceCollection services) =>
        services.AddPostgresOutbox<SmokeStore>(new StorageTable("package_smoke", "outbox"));

    public static OutgoingMessage Message(JsonElement payload) =>
        new(
            Guid.NewGuid(),
            "smoke",
            "package.smoked",
            1,
            JsonAdmission.Admit(payload, "smoke payload")
        );
}

// The outbox registration's store key; the consumer uses no EF context.
public sealed class SmokeStore;
