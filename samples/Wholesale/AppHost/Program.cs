using Gloaming.Samples.Wholesale.Orchestration;
using Gloaming.Samples.Wholesale.Orchestration.Logto;
using Microsoft.Extensions.Configuration;

// The local run: its data stays in a named volume between starts.
var builder = DistributedApplication.CreateBuilder(args);
var postgres = builder.AddWholesalePostgres("postgres").WithDataVolume();
var database = postgres.AddDatabase("wholesale", "wholesale");

// The API runs only on three restricted logins, each with a secret password parameter of its own.
// Only the finite setup holds the owner credential.
var access = builder.AddRuntimeConnection("access-runtime", database, "wholesale_access");
var sales = builder.AddRuntimeConnection("sales-runtime", database, "wholesale_sales");
var inventory = builder.AddRuntimeConnection("inventory-runtime", database, "wholesale_inventory");

var logtoDatabase = postgres.AddDatabase("logto-db", "logto");

// The Logto port is fixed because the volume keeps the issuer, which contains it.
var logto = builder.AddWholesaleLogto(
    "logto",
    postgres,
    logtoDatabase,
    port: builder.Configuration.GetValue("LocalDevelopment:LogtoPort", 58081)
);
var setup = builder.AddDemoSetup("demo-setup", database, access, sales, inventory, logto);
var api = builder.AddWholesaleApi("api", database, access, sales, inventory, setup);
var provisioning = builder.AddLogtoProvisioning(
    "logto-provisioning",
    logto,
    logtoDatabase,
    LogtoExtensions.HostUrl(api, "https"),
    builder.AddParameter("demo-user-password", secret: true)
);
api.WithLogtoSignIn(logto, provisioning);

// Nothing here can be published: provisioning needs a running Logto.
builder.OnBeforePublish(
    (_, _) =>
        throw new InvalidOperationException(
            "This AppHost is for local runs only. A deployment needs an AppHost of its own."
        )
);

await builder.Build().RunAsync();
