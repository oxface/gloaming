using System.Text.Json;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Auditing.TestSupport;
using Gloaming.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Auditing.Tests;

// No database is opened: staging refuses oversized details before it looks for a transaction.
public sealed class RegistrationTests
{
    private const int Limit = 64;

    [Theory]
    [InlineData(null)]
    [InlineData(Limit)]
    public async Task Audit_ResolvedInTwoScopes_IsOneInstancePerScopeWithTheGuardInstalled(
        int? limit
    )
    {
        var services = Contexts();
        Assert.Same(services, Add(services, limit));
        await using var provider = Build(services);
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();

        var audit = first.ServiceProvider.GetRequiredService<IAudit<AuditDatabase>>();

        Assert.IsType<EfAudit<AuditDatabase>>(audit);
        Assert.Same(audit, first.ServiceProvider.GetRequiredService<IAudit<AuditDatabase>>());
        Assert.NotSame(audit, second.ServiceProvider.GetRequiredService<IAudit<AuditDatabase>>());
        Assert.Throws<InvalidOperationException>(() =>
            provider.GetRequiredService<IAudit<AuditDatabase>>()
        );
        Assert.Equal(
            ["audit"],
            first.ServiceProvider.GetRequiredService<AuditDatabase>().VerifySaveCapabilities()
        );
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Limit)]
    public async Task Registration_RepeatedWithoutALimit_KeepsTheFirst(int? limit)
    {
        var services = Contexts();
        Add(services, limit);
        var registered = Audits(services);

        services.AddAudit<AuditDatabase>();

        Assert.Equal(registered, Audits(services));
        Assert.Single(services, item => item.ServiceType == typeof(ISaveCapability<AuditDatabase>));
        await using var provider = Build(services);
        await using var scope = provider.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<IAudit<AuditDatabase>>();
        var entry = AuditConsumer.Entry(details: AuditConsumer.Sized(Limit + 1));
        // Without the limit the details pass, and the missing transaction is what staging refuses.
        Assert.IsType(
            limit is null ? typeof(InvalidOperationException) : typeof(JsonException),
            Record.Exception(() => audit.Stage(entry)),
            exactMatch: false
        );
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Limit)]
    public void Registration_RepeatedWithALimit_ThrowsNamingTheServiceAndAddsNothing(int? limit)
    {
        var services = Contexts();
        Add(services, limit);
        var registered = services.ToArray();

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            services.AddAudit<AuditDatabase>(Limit)
        );

        Assert.Contains(typeof(IAudit<AuditDatabase>).ToString(), refusal.Message);
        Assert.Equal(registered, services);
    }

    [Fact]
    public void Registration_AfterTheApplicationsOwn_KeepsItAndAddsTheGuard()
    {
        var services = Contexts();
        services.AddScoped<IAudit<AuditDatabase>, EfAudit<AuditDatabase>>();
        var own = Audits(services);

        services.AddAudit<AuditDatabase>();

        Assert.Equal(own, Audits(services));
        Assert.Single(services, item => item.ServiceType == typeof(ISaveCapability<AuditDatabase>));
    }

    [Fact]
    public async Task Registration_WithALimitBesideAKeyedAudit_AddsTheUnkeyedOne()
    {
        var services = Contexts();
        services.AddKeyedScoped<IAudit<AuditDatabase>, EfAudit<AuditDatabase>>("import");

        services.AddAudit<AuditDatabase>(Limit);

        await using var provider = Build(services);
        await using var scope = provider.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<IAudit<AuditDatabase>>();
        Assert.NotSame(
            audit,
            scope.ServiceProvider.GetRequiredKeyedService<IAudit<AuditDatabase>>("import")
        );
        Assert.Throws<JsonException>(() =>
            audit.Stage(AuditConsumer.Entry(details: AuditConsumer.Sized(Limit + 1)))
        );
    }

    [Fact]
    public void Registrations_ForTwoContexts_StayApart()
    {
        var services = Contexts();

        services.AddAudit<AuditDatabase>(Limit).AddAudit<BareDatabase>(Limit);

        Assert.Single(services, item => item.ServiceType == typeof(IAudit<AuditDatabase>));
        Assert.Single(services, item => item.ServiceType == typeof(IAudit<BareDatabase>));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Limit_NotPositive_IsRefusedByTheRegistration(int limit)
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentOutOfRangeException>("maxDetailsBytes", () =>
            services.AddAudit<AuditDatabase>(limit)
        );
        Assert.Empty(services);
    }

    private static IServiceCollection Add(IServiceCollection services, int? limit) =>
        limit is { } bytes
            ? services.AddAudit<AuditDatabase>(bytes)
            : services.AddAudit<AuditDatabase>();

    private static ServiceDescriptor[] Audits(IServiceCollection services) =>
        [.. services.Where(item => item.ServiceType == typeof(IAudit<AuditDatabase>))];

    private static ServiceCollection Contexts()
    {
        var database = new SqliteDatabase(new SqliteFixture());
        var services = new ServiceCollection();
        services.AddSingleton<TestDatabase>(database);
        services.AddDbContext<AuditDatabase>(options =>
            database.Use(options, database.UnreachableConnection)
        );
        return services;
    }

    private static ServiceProvider Build(IServiceCollection services) =>
        services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
}
