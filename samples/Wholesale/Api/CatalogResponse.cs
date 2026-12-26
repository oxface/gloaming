using Gloaming.Samples.Wholesale.Inventory.Contracts;

namespace Gloaming.Samples.Wholesale.Api;

public sealed record CatalogResponse(TenantIdentityResponse Context, StockAvailability Stock);
