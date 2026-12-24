using Aspire.Hosting.ApplicationModel;

namespace Gloaming.Samples.Wholesale.Orchestration;

// A connection on a restricted login: its connection string, and the password beside it.
internal sealed record RuntimeConnection(
    IResourceBuilder<ConnectionStringResource> ConnectionString,
    IResourceBuilder<ParameterResource> Password
);
