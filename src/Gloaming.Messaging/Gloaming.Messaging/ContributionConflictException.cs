namespace Gloaming.Messaging;

/// <summary>A contributor added different content than it already had in the set.</summary>
public sealed class ContributionConflictException : InvalidOperationException
{
    /// <summary>Creates the exception; its message holds no key or payload.</summary>
    /// <param name="key">The contribution set's complete identity.</param>
    /// <param name="contributorId">The contributor whose content differs.</param>
    public ContributionConflictException(ContributionSetKey key, string contributorId)
        : base("The contributor already added different content to the set.")
    {
        Key = key;
        ContributorId = contributorId;
    }

    /// <summary>The contribution set's complete identity.</summary>
    public ContributionSetKey Key { get; }

    /// <summary>The contributor whose content differs.</summary>
    public string ContributorId { get; }
}
