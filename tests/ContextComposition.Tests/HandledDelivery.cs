using Gloaming.ActorIdentity;
using Gloaming.Tenancy;

namespace Gloaming.ContextCompositionTests;

// The tenant and the actor that a handler read from its scope, and what identifies the transaction.
internal sealed record HandledDelivery(TenantId Tenant, ActorContext Actor, object Transaction);
