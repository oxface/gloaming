using Gloaming.Tests.Infrastructure;

// One PostgreSQL container for the project. Every test creates its own databases and logins in it.
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]
