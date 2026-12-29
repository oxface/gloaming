namespace Gloaming.AdoNet.Tests;

// One result set of a fake command: the name of its first column, and its rows. A value that is an
// exception is one that the client can't read.
internal sealed record FakeSet(string FirstColumn, params object[][] Rows);
