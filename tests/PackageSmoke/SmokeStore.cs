using System.Text.Json;
using Gloaming.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;
using Microsoft.Extensions.DependencyInjection;

namespace PackageSmoke;

// The outbox registration's store key; the consumer uses no EF context.
public sealed class SmokeStore;
