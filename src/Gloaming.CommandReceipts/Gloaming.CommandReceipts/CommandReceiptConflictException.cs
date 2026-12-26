namespace Gloaming.CommandReceipts;

/// <summary>A receipt key already holds a receipt for different comparison input.</summary>
public sealed class CommandReceiptConflictException : InvalidOperationException
{
    /// <summary>Creates the refusal of a key that was used again with different input.</summary>
    /// <remarks>The message holds neither the key nor either input.</remarks>
    /// <param name="key">The key that was used again with different input.</param>
    public CommandReceiptConflictException(CommandReceiptKey key)
        : base("The receipt key already belongs to different input.") => Key = key;

    /// <summary>The key that was used again with different input.</summary>
    public CommandReceiptKey Key { get; }
}
