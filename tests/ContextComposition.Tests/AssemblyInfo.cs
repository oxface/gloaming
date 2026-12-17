using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database and roles.
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]
