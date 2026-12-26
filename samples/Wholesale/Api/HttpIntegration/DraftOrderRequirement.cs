using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.AspNetCore.Authorization;

namespace Gloaming.Samples.Wholesale.Api.HttpIntegration;

internal sealed record DraftOrderRequirement(DraftOrderAction Permission)
    : IAuthorizationRequirement;
