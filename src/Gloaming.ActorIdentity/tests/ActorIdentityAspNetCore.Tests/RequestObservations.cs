using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;

namespace Gloaming.ActorIdentity.AspNetCore.Tests;

internal sealed class RequestObservations
{
    internal ConcurrentDictionary<string, int> MappingCalls { get; } = new();
    internal ConcurrentDictionary<string, int> EndpointCalls { get; } = new();
    internal ConcurrentQueue<(string? Subject, string Actor)> AuthorizationActors { get; } = new();
    internal Func<HttpContext, CancellationToken, ValueTask<ActorContext?>>? Resolve { get; init; }

    // Null until the host sees a failure, so an unobserved failure cannot pass as unpublished.
    internal bool? FailurePublished { get; set; }
    internal TaskCompletionSource ResolverEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource<bool> CancellationObserved { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource BothRequestsEntered { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int OverlappingRequests;
    internal int ResolverInstances;
    internal int NativeAuthentications;
    internal int NativeAuthorizations;
    internal string? BeforeReplacement { get; set; }
}
