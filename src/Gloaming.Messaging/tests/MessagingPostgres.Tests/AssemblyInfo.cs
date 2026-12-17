using Gloaming.Tests.Infrastructure;
using Xunit.Sdk;
using Xunit.v3;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]
[assembly: Parallelization(Mode = ParallelMode.All, MaxThreads = 2)]
