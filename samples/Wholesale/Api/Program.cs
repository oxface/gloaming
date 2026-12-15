using Gloaming.Samples.Wholesale.Api;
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

// The HTTP host runs only on its two restricted logins; provisioning credentials stay out.
HostCredentials.RequireOnly(builder.Configuration, "HTTP", "Access", "Sales");
builder.AddServiceDefaults();
DemoComposition.AddServices(builder.Services, builder.Configuration);
builder.Services.AddOrganizationTenancyFromRoute("organization");
var app = builder.Build();
await ApiLogins.VerifyAsync(
    builder.Configuration.GetConnectionString("Access")!,
    builder.Configuration.GetConnectionString("Sales")!,
    CancellationToken.None
);

DemoComposition.ConfigureHttp(app);
RuntimeHealthEndpoints.Map(app);
DemoComposition.MapOrganizationEndpoints(
    app,
    "/organizations/{organization}/catalog",
    "/organizations/{organization}/identity",
    "/organizations/{organization}/stock/{sku}"
);
Gloaming.Samples.Wholesale.Api.Endpoints.CustomerProfileEndpoints.Map(
    app,
    "/organizations/{organization}/customers/{customerId:guid}/profile"
);
Gloaming.Samples.Wholesale.Api.Endpoints.MembershipEndpoints.Map(
    app,
    "/organizations/{organization}/memberships/{membershipId:guid}"
);
Gloaming.Samples.Wholesale.Api.Endpoints.DraftOrderEndpoints.Map(
    app,
    "/organizations/{organization}/draft-orders"
);
await app.RunAsync();
