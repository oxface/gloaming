using Gloaming.Tests.Infrastructure;

// The workflow suite's database files; the storage suite creates its own.
[assembly: AssemblyFixture(typeof(SqliteFixture))]
