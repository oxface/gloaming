using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;

namespace Gloaming.Tenancy.AspNetCore.Tests;

internal sealed class RequestObservations
{
    internal ConcurrentDictionary<string, int> MappingCalls { get; } = new();
    internal ConcurrentDictionary<string, int> EndpointCalls { get; } = new();
    internal ConcurrentQueue<string?> Principals { get; } = new();
    internal string? BaseDomain { get; init; }
    internal bool FromUser { get; init; }
    internal Func<HttpContext, CancellationToken, ValueTask<TenantContext?>>? Resolve { get; init; }
    internal Action<HttpContext>? BeforeTenant { get; init; }

    // Null until the host sees a failure, so an unobserved failure cannot pass as unpublished.
    internal bool? FailurePublished { get; set; }
    internal TaskCompletionSource<bool> Cancelled { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource BothEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int OverlappingRequests;
    internal int ResolverInstances;
}
