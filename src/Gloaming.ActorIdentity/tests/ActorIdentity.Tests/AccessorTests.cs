using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Gloaming.ActorIdentity;

namespace Gloaming.ActorIdentity.Tests;

[SuppressMessage(
    "Performance",
    "CA1859:Use concrete types when possible",
    Justification = "These tests exercise the public reader and initializer interfaces."
)]
public sealed class AccessorTests
{
    [Fact]
    public void Context_ReadBeforeInitialization_IsRejectedRatherThanAnonymous()
    {
        using var holder = new ActorContextAccessor();
        IActorContextAccessor reader = holder;
        IActorContextInitializer initializer = holder;

        Assert.Throws<InvalidOperationException>(() => reader.Current);
        Assert.Throws<ArgumentNullException>(() => initializer.Initialize(null!));
        Assert.Throws<InvalidOperationException>(() => reader.Current);

        ActorContext deliberate = new ActorContext(Actor.Anonymous);
        initializer.Initialize(deliberate);
        Assert.Same(deliberate, reader.Current);
    }

    [Fact]
    public void Initialization_Repeated_IsRejectedAndKeepsTheFirstContext()
    {
        using var holder = new ActorContextAccessor();
        IActorContextAccessor reader = holder;
        IActorContextInitializer initializer = holder;
        ActorContext first = new ActorContext(Actor.Anonymous);
        initializer.Initialize(first);

        Assert.Throws<InvalidOperationException>(() => initializer.Initialize(first));
        Assert.Throws<InvalidOperationException>(() =>
            initializer.Initialize(new ActorContext(Actor.System(new ActorId("workflow"))))
        );
        Assert.Same(first, reader.Current);
    }

    // Many rounds, because one attempt rarely overlaps: a separate check and assignment lets both
    // callers of some round succeed. On a loaded machine the test stops after five seconds.
    [Fact]
    public async Task Initialization_ByCompetingCallers_PublishesExactlyOneContext()
    {
        const int MaxRounds = 10_000;
        ActorContext[] contexts =
        [
            new ActorContext(Actor.System(new ActorId("alpha"))),
            new ActorContext(Actor.System(new ActorId("beta"))),
        ];
        var holders = Enumerable
            .Range(0, MaxRounds)
            .Select(_ => new ActorContextAccessor())
            .ToArray();
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        int rounds = MaxRounds;
        int arrived = 0;
        long started = Stopwatch.GetTimestamp();

        bool[][] succeeded = await Task.WhenAll(CompeteAsync(0), CompeteAsync(1))
            .WaitAsync(TimeSpan.FromSeconds(30), cancellation);

        for (int i = 0; i < rounds; i++)
        {
            Assert.NotEqual(succeeded[0][i], succeeded[1][i]);
            Assert.Same(contexts[succeeded[0][i] ? 0 : 1], holders[i].Current);
        }

        Task<bool[]> CompeteAsync(int caller) =>
            Task.Factory.StartNew(
                () => Compete(caller),
                cancellation,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );

        bool[] Compete(int caller)
        {
            var won = new bool[MaxRounds];
            for (int round = 0; ; round++)
            {
                // Only the first caller ends the test early, and before it reaches the round, so
                // that both callers stop at the same one.
                if (caller == 0 && Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(5))
                    Volatile.Write(ref rounds, round);

                // Spin until both callers reach this round, so that their calls overlap.
                Interlocked.Increment(ref arrived);
                var wait = new SpinWait();
                while (Volatile.Read(ref arrived) < contexts.Length * (round + 1))
                {
                    cancellation.ThrowIfCancellationRequested();

                    wait.SpinOnce(sleep1Threshold: -1);
                }

                if (round >= Volatile.Read(ref rounds))
                    return won;

                try
                {
                    holders[round].Initialize(contexts[caller]);
                    won[round] = true;
                }
                catch (InvalidOperationException) { }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsAndInitialization_AfterRepeatedDisposal_AreRejected(bool initialize)
    {
        var holder = new ActorContextAccessor();
        IActorContextAccessor reader = holder;
        IActorContextInitializer initializer = holder;
        ActorContext context = new ActorContext(Actor.Anonymous);
        if (initialize)
        {
            initializer.Initialize(context);
        }

        holder.Dispose();
        holder.Dispose();
        Assert.Throws<ObjectDisposedException>(() => reader.Current);
        Assert.Throws<ObjectDisposedException>(() => initializer.Initialize(context));
    }
}
