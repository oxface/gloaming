using Gloaming.Tests.Infrastructure;

// No server: each test creates its own database file.
[assembly: AssemblyFixture(typeof(SqliteFixture))]
