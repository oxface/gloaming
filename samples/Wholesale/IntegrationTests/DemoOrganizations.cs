using Gloaming.Samples.Wholesale.Access.Contracts;
using Gloaming.Samples.Wholesale.Worker;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

/// <summary>The demonstration Organizations that fixtures admit explicitly.</summary>
internal static class DemoOrganizations
{
    internal const string Alpha = "wholesale-alpha";
    internal const string Beta = "wholesale-beta";

    internal static AdmittedOrganizations Admitted() => new([Alpha, Beta]);

    /// <summary>Adds the same admitted set to a Worker child-process environment.</summary>
    internal static Dictionary<string, string> Admit(Dictionary<string, string> environment)
    {
        environment[nameof(WorkerOptions.AdmittedOrganizations) + "__0"] = Alpha;
        environment[nameof(WorkerOptions.AdmittedOrganizations) + "__1"] = Beta;
        return environment;
    }
}
