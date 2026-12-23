using Gloaming.Samples.Wholesale.Api;

bool initializeDemo = args is ["--initialize-demo"];
var builder = WebApplication.CreateBuilder(initializeDemo ? [] : args);
DemoDatabasePasswords.Apply(builder.Configuration);
if (initializeDemo)
{
    await DemoSetup.InitializeAsync(builder.Configuration, CancellationToken.None);
    Console.WriteLine("Wholesale demo initialized; HTTP host was not started.");
    return;
}

// Services, the login check, middleware and routes, in that order.
var app = await DemoComposition.BuildAsync(builder);
await app.RunAsync();
