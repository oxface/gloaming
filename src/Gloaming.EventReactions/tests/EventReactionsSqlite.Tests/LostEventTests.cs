using Gloaming.EventReactions.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventReactions.Sqlite.Tests;

// A save whose model lacks the declaration is refused. A transient source that loses events is not
// told apart from one that works: the tests of sources hold what a check by a second collection breaks.
public sealed class LostEventTests(SqliteFixture sqlite)
{
    private readonly SqliteDatabase _database = new(sqlite);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Until the reaction acknowledges an event, a second collection would raise it once more.
    [Fact]
    public async Task TransientSource_RaisingUnacknowledgedEventsInAScopedBuffer_IsHandledOnce()
    {
        var (error, stored) = await SaveAsync<JournalContext>(
            services =>
            {
                services.AddTransient<CopyingSource>();
                AddReactions<JournalContext, CopyingSource>(services);
            },
            operation => operation.GetRequiredService<Request>().Unacknowledged.Add(new("reaction"))
        );

        Assert.Null(error);
        Assert.Equal(["caller", "reaction"], stored);
    }

    // Two collections return different buffers, although both live as long as the operation.
    [Fact]
    public async Task TransientSource_AlternatingBetweenTwoScopedBuffers_IsHandled()
    {
        var (error, stored) = await SaveAsync<JournalContext>(
            services =>
            {
                services.AddTransient<AlternatingSource>();
                AddReactions<JournalContext, AlternatingSource>(services);
            },
            operation => operation.GetRequiredService<Request>().Events.Raise(new Noted("reaction"))
        );

        Assert.Null(error);
        Assert.Equal(["caller", "reaction"], stored);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Save_WhenTheModelOmitsEventReactions_IsRejectedAndNothingIsStored(
        bool raised,
        bool synchronous
    )
    {
        var (error, stored) = await SaveAsync<UndeclaredContext>(
            AddReactions<UndeclaredContext, RequestSource>,
            operation =>
            {
                if (raised)
                    operation.GetRequiredService<Request>().Events.Raise(new Noted("reaction"));
            },
            synchronous
        );

        string message = Assert.IsType<InvalidOperationException>(error).Message;
        Assert.Contains(nameof(UndeclaredContext), message, StringComparison.Ordinal);
        Assert.Contains("HasEventReactions", message, StringComparison.Ordinal);
        Assert.Empty(stored);
    }

    private static void AddReactions<TContext, TSource>(IServiceCollection services)
        where TContext : DbContext
        where TSource : class, IPendingEventSource =>
        services.AddEventReactions<TContext, Module>(reactions =>
            reactions.CollectSources<TSource>().AddReaction<Noted, WriteEntry<TContext>>()
        );

    // Saves a row of the caller's and commits either way, so the stored texts show what the save
    // wrote, refused or not.
    private async Task<(Exception? Error, string[] Stored)> SaveAsync<TContext>(
        Action<IServiceCollection> configure,
        Action<IServiceProvider> raise,
        bool synchronous = false
    )
        where TContext : DbContext
    {
        string connection = await _database.CreateDatabaseAsync(Token);
        var services = new ServiceCollection();
        services.AddDbContext<TContext>(options => _database.Use(options, connection));
        services.AddScoped<Request>();
        configure(services);
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        Exception? error;
        await using (var operation = provider.CreateAsyncScope())
        {
            var database = operation.ServiceProvider.GetRequiredService<TContext>();
            await database.Database.EnsureCreatedAsync(Token);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            database.Add(new Entry { Text = "caller" });
            raise(operation.ServiceProvider);
            error = synchronous
                ? Record.Exception(() => database.SaveChanges())
                : await Record.ExceptionAsync(() => database.SaveChangesAsync(Token));
            await transaction.CommitAsync(Token);
        }

        await using var observer = provider.CreateAsyncScope();
        return (
            error,
            await observer
                .ServiceProvider.GetRequiredService<TContext>()
                .Set<Entry>()
                .Select(row => row.Text)
                .OrderBy(text => text)
                .ToArrayAsync(Token)
        );
    }

    private sealed class Module;

    private sealed record Noted(string Text);

    private sealed class Entry
    {
        public Guid Id { get; set; }
        public required string Text { get; set; }
    }

    private sealed class WriteEntry<TContext>(TContext database, Request request)
        : IEventReaction<Noted>,
            ISynchronousEventReaction<Noted>
        where TContext : DbContext
    {
        public void Handle(Noted eventData)
        {
            request.Unacknowledged.Remove(eventData);
            database.Add(new Entry { Text = eventData.Text });
        }

        public Task HandleAsync(Noted eventData, CancellationToken cancellationToken)
        {
            Handle(eventData);
            return Task.CompletedTask;
        }
    }

    private sealed class Request
    {
        internal PendingEvents Events { get; private set; } = new();

        internal PendingEvents Standby { get; private set; } = new();

        internal List<Noted> Unacknowledged { get; } = [];

        internal void Swap() => (Events, Standby) = (Standby, Events);
    }

    private sealed class RequestSource(Request request) : IPendingEventSource
    {
        public IEnumerable<PendingEvents> Collect() => [request.Events];
    }

    private sealed class CopyingSource(Request request) : IPendingEventSource
    {
        public IEnumerable<PendingEvents> Collect()
        {
            foreach (var noted in request.Unacknowledged)
                request.Events.Raise(noted);

            return [request.Events];
        }
    }

    private sealed class AlternatingSource(Request request) : IPendingEventSource
    {
        public IEnumerable<PendingEvents> Collect()
        {
            request.Swap();
            return [request.Standby];
        }
    }

    private sealed class JournalContext(DbContextOptions<JournalContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasEventReactions();
            modelBuilder.Entity<Entry>();
        }
    }

    private sealed class UndeclaredContext(DbContextOptions<UndeclaredContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<Entry>();
    }
}
