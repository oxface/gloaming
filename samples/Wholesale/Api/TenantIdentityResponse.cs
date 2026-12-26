using Gloaming.ActorIdentity;

namespace Gloaming.Samples.Wholesale.Api;

public sealed record TenantIdentityResponse(ActorKind Kind, string? ActorId, string TenantId);
