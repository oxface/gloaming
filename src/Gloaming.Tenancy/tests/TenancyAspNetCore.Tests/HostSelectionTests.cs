using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tenancy.AspNetCore.Tests;

public sealed class HostSelectionTests
{
    [Fact]
    public void RouteCandidate_WithSpacesAndMixedCase_IsReturnedUnchanged()
    {
        var context = new DefaultHttpContext();
        context.Request.RouteValues["organization"] = " AcMe ";
        Assert.Equal(" AcMe ", HttpTenantCandidates.FromRoute(context, "organization"));
    }

    [Fact]
    public void SubdomainCandidate_FromAnUpperCaseHost_IsLowerCase()
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString("ACME.TENANTS.EXAMPLE.TEST.:8443");
        Assert.Equal("acme", HttpTenantCandidates.FromSubdomain(context, "tenants.example.test"));
    }

    [Theory]
    [InlineData("*.example.test")]
    [InlineData("127.0.0.1")]
    public async Task InvalidBaseDomain_OnSubdomainRegistration_IsRejected(string domain)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            TestApplication.StartAsync(
                observations: new RequestObservations { BaseDomain = domain }
            )
        );
    }

    [Theory]
    [InlineData("acme.tenants.example.test", 200, "tenant-alpha")]
    [InlineData("ACME.TENANTS.EXAMPLE.TEST.:8443", 200, "tenant-alpha")]
    [InlineData("tenants.example.test", 200, "tenantless")]
    [InlineData("unknown.tenants.example.test", 422, "")]
    [InlineData("acme.other.test", 422, "")]
    [InlineData("nested.acme.tenants.example.test", 422, "")]
    [InlineData("127.0.0.1:8443", 422, "")]
    [InlineData("-acme.tenants.example.test", 422, "")]
    public async Task SubdomainSelection_ForARequestHost_IsBoundedToOneLabelAndIgnoresOtherSources(
        string host,
        int status,
        string tenant
    )
    {
        var observations = new RequestObservations { BaseDomain = "tenants.example.test." };
        await using var app = await TestApplication.StartAsync(observations: observations);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/optional/beta");
        request.Headers.Host = host;
        request.Headers.Add("X-Forwarded-Host", "beta.tenants.example.test");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(
            tenant,
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
    }

    // Native host filtering admits the apex and every subdomain depth; one-label selection
    // belongs to the tenancy preset above, not to the allowed-host list.
    [Theory]
    [InlineData("tenants.example.test", 200)]
    [InlineData("tenants.example.test.", 200)]
    [InlineData("acme.tenants.example.test", 200)]
    [InlineData("ACME.TENANTS.EXAMPLE.TEST.:8443", 200)]
    [InlineData("nested.acme.tenants.example.test", 200)]
    [InlineData("replaced.test", 400)]
    [InlineData("acme.other.test", 400)]
    [InlineData("eviltenants.example.test", 400)]
    [InlineData("tenants.example.test.evil", 400)]
    public async Task AllowedHosts_ReplacedBySubdomainHosts_AdmitOnlyTheBaseDomainAndItsSubdomains(
        string host,
        int status
    )
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = "Testing" }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddHostFiltering(options =>
        {
            options.AllowedHosts = ["replaced.test"];
            options.UseTenantSubdomainHosts("tenants.example.test.");
        });
        await using var app = builder.Build();
        app.MapGet("/", () => "admitted");
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = host;
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(status, (int)response.StatusCode);
    }

    [Fact]
    public void ReturnedOptions_AfterSubdomainHostsAreApplied_AreTheSameInstance()
    {
        var options = new HostFilteringOptions();
        Assert.Same(options, options.UseTenantSubdomainHosts("tenants.example.test"));
    }

    [Theory]
    [InlineData("*.example.test")]
    [InlineData("127.0.0.1")]
    [InlineData(" ")]
    public void InvalidBaseDomain_OnHostFilteringSetup_IsRejectedAndKeepsTheHostList(string domain)
    {
        var options = new HostFilteringOptions { AllowedHosts = ["kept.test"] };
        Assert.ThrowsAny<ArgumentException>(() => options.UseTenantSubdomainHosts(domain));
        Assert.Equal("kept.test", Assert.Single(options.AllowedHosts));
    }

    // ASP.NET Core decodes an "xn--" host to Unicode in Request.Host. None of the characters used
    // here maps differently between ICU and NLS. The test server delivers the two Unicode hosts;
    // Kestrel answers them with 400.
    [Theory]
    [InlineData("xn--mnchen-3ya.tenants.example.test")]
    [InlineData("XN--MNCHEN-3YA.TENANTS.EXAMPLE.TEST.:8443")]
    [InlineData("xn--MNCHEN-3YA.tenants.example.test")]
    [InlineData("münchen.tenants.example.test")]
    [InlineData("MÜNCHEN.tenants.example.test")]
    public async Task SubdomainCandidate_FromAnInternationalizedHost_IsTheLowerCaseAsciiLabel(
        string host
    )
    {
        await using var app = await StartCandidateEchoAsync();
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = host;
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal(
            "xn--mnchen-3ya",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
    }

    // IDNA 2003 maps the sharp s of this label to "ss"; the candidate is the label as sent.
    [Theory]
    [InlineData("xn--strae-oqa.tenants.example.test")]
    [InlineData("XN--STRAE-OQA.TENANTS.EXAMPLE.TEST")]
    public void SubdomainCandidate_FromAPunycodeHostWithASharpS_IsTheSentLabelInLowerCase(
        string host
    )
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Host = host;
        Assert.Equal(
            "xn--strae-oqa",
            HttpTenantCandidates.FromSubdomain(context, "tenants.example.test")
        );
    }

    // No test server here: hosting itself reads Request.Host, which throws on undecodable punycode
    // before the application runs.
    [Theory]
    [InlineData("xn--a.tenants.example.test")]
    [InlineData("XN--A.TENANTS.EXAMPLE.TEST")]
    [InlineData("xn--abc-.tenants.example.test:8443")]
    [InlineData("nested.xn--mnchen-3ya.tenants.example.test")]
    [InlineData("xn--mnchen-3ya.xn--mnchen-3ya.tenants.example.test")]
    public void UnconvertibleOrNestedPunycodeHost_OnSubdomainSelection_IsRejected(string host)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Host = host;
        Assert.Throws<HttpTenantResolutionException>(() =>
            HttpTenantCandidates.FromSubdomain(context, "tenants.example.test")
        );
    }

    private static async Task<WebApplication> StartCandidateEchoAsync()
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = "Testing" }
        );
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        app.Run(async context =>
        {
            try
            {
                await context.Response.WriteAsync(
                    HttpTenantCandidates.FromSubdomain(context, "tenants.example.test")
                        ?? "tenantless"
                );
            }
            catch (HttpTenantResolutionException)
            {
                context.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            }
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }
}
