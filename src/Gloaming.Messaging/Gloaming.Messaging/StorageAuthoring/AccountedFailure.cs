namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>A normalized failure decision, ready for a store's accounting statement.</summary>
/// <param name="Code">The failure code to store.</param>
/// <param name="RetryDelay">The nonnegative delay before the message is eligible again, or null to
/// dead-letter it.</param>
public readonly record struct AccountedFailure(string Code, TimeSpan? RetryDelay);
