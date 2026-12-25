namespace Gloaming.CommandReceipts;

/// <summary>The retained logical key belongs to different comparison input.</summary>
public sealed class CommandReceiptConflictException : InvalidOperationException
{
    /// <summary>Reports an input conflict; the message holds neither the key nor either
    /// input.</summary>
    /// <param name="key">The key that was used again with different input.</param>
    public CommandReceiptConflictException(CommandReceiptKey key)
        : base("The receipt key already belongs to different input.") => Key = key;

    /// <summary>The key that was used again with different input.</summary>
    public CommandReceiptKey Key { get; }
}
