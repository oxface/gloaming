using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.TestHost;

namespace Gloaming.ActorIdentity.AspNetCore.Tests;

public sealed class ReExecutionTests
{
    public enum ReExecution
    {
        StatusCodePages = 1,
        StatusCodePagesInNewScope = 2,
        ExceptionHandler = 3,
        ExceptionHandlerInNewScope = 4,
        StatusCodePagesAroundExceptionHandlerInNewScope = 5,
    }

    private const string Identified = "Human:application-alpha:none";
    private const string Anonymous = "Anonymous:none:none";
    private const string Rejected =
        "rejected: An established actor cannot be reused with a different request principal.";

    public static TheoryData<ReExecution, string?, bool, string> FirstActorCases
    {
        get
        {
            var cases = new TheoryData<ReExecution, string?, bool, string>();
            foreach (ReExecution reExecution in ReExecutions)
            foreach (string? subject in new[] { null, "external-alpha" })
            foreach (bool observedFirstPass in new[] { false, true })
            foreach (
                string target in new[]
                {
                    TestApplication.ErrorPath,
                    TestApplication.ObservedErrorPath,
                }
            )
                cases.Add(reExecution, subject, observedFirstPass, target);

            return cases;
        }
    }

    public static TheoryData<ReExecution> ReExecutionCases => new(ReExecutions);

    private static ReExecution[] ReExecutions =>
        [
            ReExecution.StatusCodePages,
            ReExecution.StatusCodePagesInNewScope,
            ReExecution.ExceptionHandler,
            ReExecution.ExceptionHandlerInNewScope,
        ];

    // Paths without a policy establish through the middleware alone. The "-observed" paths run
    // a policy, so the wrapped evaluator establishes first and an authorization handler reads
    // the actor before the endpoint does.
    [Theory]
    [MemberData(nameof(FirstActorCases))]
    public async Task FirstActor_OnReExecutionAfterEstablishment_IsKeptWithoutResolvingAgain(
        ReExecution reExecution,
        string? subject,
        bool observedFirstPass,
        string target
    )
    {
        var observations = new RequestObservations();
        await using var app = await TestApplication.StartAsync(
            observations,
            fallbackPolicy: false,
            reExecution: reExecution,
            reExecutionPath: target
        );
        using var client = app.GetTestClient();
        string first = FirstPass(reExecution) + (observedFirstPass ? "-observed" : "");
        using var request = subject is null
            ? new HttpRequestMessage(HttpMethod.Get, first)
            : TestApplication.Request(app, first, subject);
        using var response = await client.SendAsync(request, Token);

        string expected = subject is null ? Anonymous : Identified;
        Assert.Equal(expected, await response.Content.ReadAsStringAsync(Token));
        Assert.Equal(ReExecutedStatus(reExecution), response.StatusCode);
        Assert.Equal(1, observations.EndpointCalls[first]);
        Assert.Equal(1, observations.EndpointCalls[target]);
        // The resolver maps the request principal once, in the first pass, also when a fresh
        // error scope authenticates the request again.
        if (subject is null)
            Assert.Empty(observations.MappingCalls);
        else
            Assert.Equal((first, 1), Single(observations.MappingCalls));

        int observedPasses =
            (observedFirstPass ? 1 : 0) + (target == TestApplication.ObservedErrorPath ? 1 : 0);
        Assert.Equal(
            Enumerable.Repeat((subject, expected), observedPasses),
            observations.AuthorizationActors
        );
    }

    // Leaving a fresh error scope returns to the scope that already holds the first actor.
    [Theory]
    [InlineData(null)]
    [InlineData("external-alpha")]
    public async Task NestedReExecution_ReturningToTheOriginalScope_KeepsTheFirstActor(
        string? subject
    )
    {
        var observations = new RequestObservations();
        await using var app = await TestApplication.StartAsync(
            observations,
            fallbackPolicy: false,
            reExecution: ReExecution.StatusCodePagesAroundExceptionHandlerInNewScope
        );
        using var client = app.GetTestClient();
        using var request = subject is null
            ? new HttpRequestMessage(HttpMethod.Get, "/fault")
            : TestApplication.Request(app, "/fault", subject);
        using var response = await client.SendAsync(request, Token);

        Assert.Equal(
            subject is null ? Anonymous : Identified,
            await response.Content.ReadAsStringAsync(Token)
        );
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1, observations.EndpointCalls["/fault"]);
        Assert.Equal(1, observations.EndpointCalls[TestApplication.EmptyErrorPath]);
        Assert.Equal(1, observations.EndpointCalls[TestApplication.ErrorPath]);
        if (subject is null)
            Assert.Empty(observations.MappingCalls);
        else
            Assert.Equal(("/fault", 1), Single(observations.MappingCalls));
    }

    // The principal check still applies within each scope: after the error scope has received
    // the first actor, replacing the principal before the middleware is rejected.
    [Theory]
    [MemberData(nameof(ReExecutionCases))]
    public async Task ReplacedPrincipal_DuringReExecution_IsRejected(ReExecution reExecution)
    {
        var observations = new RequestObservations();
        await using var app = await TestApplication.StartAsync(
            observations,
            fallbackPolicy: false,
            replacePrincipalAt: TestApplication.ObservedErrorPath,
            reExecution: reExecution,
            reExecutionPath: TestApplication.ObservedErrorPath
        );
        using var client = app.GetTestClient();
        string first = FirstPass(reExecution);
        using var request = TestApplication.Request(app, first, "external-alpha");
        using var response = await client.SendAsync(request, Token);

        Assert.Equal(Rejected, await response.Content.ReadAsStringAsync(Token));
        Assert.Equal(Identified, observations.BeforeReplacement);
        Assert.Equal((first, 1), Single(observations.EndpointCalls));
        Assert.Equal((first, 1), Single(observations.MappingCalls));
    }

    // A policy that selects other schemes replaces HttpContext.User in the first pass, and the
    // same-scope re-execution authenticates the default scheme again; that is a replacement too.
    [Fact]
    public async Task DefaultSchemePrincipal_RestoredBySameScopeReExecution_IsRejected()
    {
        var observations = new RequestObservations();
        await using var app = await TestApplication.StartAsync(
            observations,
            fallbackPolicy: false,
            reExecution: ReExecution.StatusCodePages
        );
        using var client = app.GetTestClient();
        using var request = TestApplication.Request(app, "/selected", "external-alpha");
        using var response = await client.SendAsync(request, Token);

        Assert.Equal(Rejected, await response.Content.ReadAsStringAsync(Token));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal((null, Anonymous), Assert.Single(observations.AuthorizationActors));
        Assert.Empty(observations.EndpointCalls);
        Assert.Empty(observations.MappingCalls);
    }

    // The same first pass in a fresh scope: the error path authenticates the default scheme and
    // sees the cookie user, while attribution keeps the first pass's anonymous actor. The
    // fresh scope constructs its own evaluator, and with it the resolver, but never invokes it.
    [Fact]
    public async Task FreshScopeReExecution_WithADifferentAuthenticatedUser_KeepsTheFirstActor()
    {
        var observations = new RequestObservations();
        await using var app = await TestApplication.StartAsync(
            observations,
            fallbackPolicy: false,
            reExecution: ReExecution.StatusCodePagesInNewScope,
            reExecutionPath: TestApplication.ObservedErrorPath
        );
        using var client = app.GetTestClient();
        using var request = TestApplication.Request(app, "/selected", "external-alpha");
        using var response = await client.SendAsync(request, Token);

        Assert.Equal(Anonymous, await response.Content.ReadAsStringAsync(Token));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(
            [(null, Anonymous), ("external-alpha", Anonymous)],
            observations.AuthorizationActors
        );
        Assert.Equal((TestApplication.ObservedErrorPath, 1), Single(observations.EndpointCalls));
        Assert.Empty(observations.MappingCalls);
        Assert.Equal(2, observations.ResolverInstances);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static (string Path, int Count) Single(ConcurrentDictionary<string, int> calls)
    {
        KeyValuePair<string, int> call = Assert.Single(calls);
        return (call.Key, call.Value);
    }

    private static string FirstPass(ReExecution reExecution) =>
        reExecution is ReExecution.StatusCodePages or ReExecution.StatusCodePagesInNewScope
            ? "/absent"
            : "/fault";

    private static HttpStatusCode ReExecutedStatus(ReExecution reExecution) =>
        reExecution is ReExecution.StatusCodePages or ReExecution.StatusCodePagesInNewScope
            ? HttpStatusCode.NotFound
            : HttpStatusCode.InternalServerError;
}
