using Gloaming.Tests.Infrastructure;

// The database files of the workflow and mapping cases; the storage cases create their own.
[assembly: AssemblyFixture(typeof(SqliteFixture))]
