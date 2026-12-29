using Gloaming.Samples.Wholesale.Api;
using Gloaming.Samples.Wholesale.Api.Endpoints;
using Gloaming.Samples.Wholesale.Api.HttpIntegration;
using Gloaming.Samples.Wholesale.ServiceDefaults;

bool initializeDemo = args is ["--initialize-demo"];
var builder = WebApplication.CreateBuilder(initializeDemo ? [] : args);
DemoDatabasePasswords.Apply(builder.Configuration);
if (initializeDemo)
{
    await DemoSetup.InitializeAsync(builder.Configuration, CancellationToken.None);
    Console.WriteLine("Wholesale demo initialized; HTTP host was not started.");
    return;
}

// The HTTP host runs only on its three restricted logins; provisioning credentials stay out.
HostCredentials.RequireOnly(builder.Configuration, "HTTP", "Access", "Sales", "Inventory");

builder.AddServiceDefaults();
DemoComposition.AddServices(builder.Services, builder.Configuration);
builder.Services.AddOrganizationTenancyFromRoute("organization");
var app = builder.Build();
await ApiLogins.VerifyAsync(
    builder.Configuration.GetConnectionString("Access")!,
    builder.Configuration.GetConnectionString("Sales")!,
    builder.Configuration.GetConnectionString("Inventory")!,
    CancellationToken.None
);
await ApiStorage.VerifyAsync(
    app.Services,
    builder.Configuration.GetConnectionString("Sales")!,
    CancellationToken.None
);

DemoComposition.ConfigureHttp(app);
RuntimeHealthEndpoints.Map(app);
OrganizationEndpoints.Map(
    app,
    "/organizations/{organization}/catalog",
    "/organizations/{organization}/identity",
    "/organizations/{organization}/stock/{sku}"
);
CustomerProfileEndpoints.Map(
    app,
    "/organizations/{organization}/customers/{customerId:guid}/profile"
);
MembershipEndpoints.Map(app, "/organizations/{organization}/memberships/{membershipId:guid}");
DraftOrderEndpoints.Map(app, "/organizations/{organization}/draft-orders");
await app.RunAsync();
