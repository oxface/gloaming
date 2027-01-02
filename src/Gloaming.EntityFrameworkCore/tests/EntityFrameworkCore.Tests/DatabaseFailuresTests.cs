using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore.Tests;

// Which exceptions the check reads. What Npgsql throws for real is proven in the PostgreSQL suite.
public sealed class DatabaseFailuresTests
{
    [Theory]
    [InlineData("40001", true)]
    [InlineData("40P01", true)]
    // Another rollback of class 40, a unique violation, and a driver that reports no SQLSTATE.
    [InlineData("40002", false)]
    [InlineData("23505", false)]
    [InlineData(null, false)]
    public void SqlState_AnywhereInTheChain_DecidesTheAnswer(string? sqlState, bool expected)
    {
        var cause = new DatabaseFailure(sqlState);
        Exception[] chains =
        [
            cause,
            new DbUpdateConcurrencyException("save", cause),
            new InvalidOperationException("wrapper", new DbUpdateException("save", cause)),
            new DbUpdateException("save", new DatabaseFailure(null, cause)),
        ];

        Assert.All(chains, failure =>
            Assert.Equal(expected, DatabaseFailures.IsSerializationFailureOrDeadlock(failure))
        );
    }

    // The limit, not the wish: InnerException of an aggregate is its first child.
    [Fact]
    public void AggregateFailure_WithSeveralChildren_IsReadThroughItsFirstChildOnly()
    {
        var deadlock = new DatabaseFailure("40P01");
        var other = new InvalidOperationException("other");

        Assert.True(
            DatabaseFailures.IsSerializationFailureOrDeadlock(
                new AggregateException(deadlock, other)
            )
        );
        Assert.False(
            DatabaseFailures.IsSerializationFailureOrDeadlock(
                new AggregateException(other, deadlock)
            )
        );
    }

    [Fact]
    public void StaleVersion_WithoutADatabaseFailure_IsNotRecognized() =>
        Assert.False(
            DatabaseFailures.IsSerializationFailureOrDeadlock(
                new DbUpdateConcurrencyException("no row was updated")
            )
        );

    [Fact]
    public void MissingFailure_WhenChecked_IsRefused() =>
        Assert.Throws<ArgumentNullException>(() =>
            DatabaseFailures.IsSerializationFailureOrDeadlock(null!)
        );

    private sealed class DatabaseFailure(string? sqlState, Exception? inner = null)
        : DbException("database", inner)
    {
        public override string? SqlState => sqlState;
    }
}
