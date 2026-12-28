namespace Gloaming.AdoNet.StorageAuthoring;

/// <summary>The rows of a command that returns two result sets.</summary>
/// <typeparam name="TFirst">What a row of the first set became.</typeparam>
/// <typeparam name="TSecond">What a row of the second set became.</typeparam>
/// <param name="First">The rows of the first set, in the order in which they arrived.</param>
/// <param name="Second">The rows of the second set, in the order in which they arrived.</param>
public sealed record DriverRowSets<TFirst, TSecond>(
    IReadOnlyList<TFirst> First,
    IReadOnlyList<TSecond> Second
);
