namespace Gloaming.Messaging;

/// <summary>A contributor added different content than it already had in the set.</summary>
public sealed class ContributionConflictException : InvalidOperationException
{
    /// <summary>Creates the exception; its message holds no key or payload.</summary>
    public ContributionConflictException()
        : base("The contributor already added different content to the set.") { }
}
