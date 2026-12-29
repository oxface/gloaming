using System.Data.Common;

namespace Gloaming.AdoNet.Tests;

// What a driver throws for a statement that the database refused.
internal sealed class DatabaseFailure() : DbException("refused");
