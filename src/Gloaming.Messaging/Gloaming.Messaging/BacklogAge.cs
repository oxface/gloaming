namespace Gloaming.Messaging;

// The one rule for the ages that the backlog reads report. An age is negative when the database's clock
// was set back after a row was written.
internal static class BacklogAge
{
    internal static TimeSpan? NotNegative(TimeSpan? age) =>
        age < TimeSpan.Zero ? TimeSpan.Zero : age;
}
