namespace Gloaming.Messaging.TestSupport;

// Bounds that only end a test that would otherwise hang. No test passes because one elapsed.
public static class Limits
{
    // For an operation that must finish while another transaction is open. One that waits for that
    // transaction never finishes, so the bound can be generous on a loaded machine.
    public static readonly TimeSpan WithoutWaiting = TimeSpan.FromSeconds(30);
}
