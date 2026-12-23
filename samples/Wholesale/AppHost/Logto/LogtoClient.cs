namespace Gloaming.Samples.Wholesale.AppHost.Logto;

// The web client's credentials. Logto generates both and accepts neither from the caller.
internal sealed record LogtoClient(string Id, string Secret);
