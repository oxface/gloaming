using System.Globalization;
using Gloaming.Messaging.Recurrence;

namespace Gloaming.Messaging.Tests;

// What a calendar refuses before it describes itself.
public sealed class RecurrenceCalendarTests
{
    // The description names the anchor exactly, so an anchor read back from storage at another
    // precision, or built in the host's local zone, would describe another calendar.
    [Theory]
    [InlineData("2026-11-04T00:00:00+02:00")]
    [InlineData("2026-11-04T00:00:00.0000001Z")]
    public void CronCalendar_WithAnAnchorNotUtcAtWholeMicroseconds_IsRejected(string anchor) =>
        Assert.Equal(
            "anchor",
            Assert
                .Throws<ArgumentException>(() =>
                    Cron("0 1 * * *", TimeZoneInfo.Utc, Instant(anchor))
                )
                .ParamName
        );

    private static CronRecurrenceCalendar Cron(
        string expression,
        TimeZoneInfo zone,
        DateTimeOffset anchor
    ) => new("v1", anchor, expression, RecurrenceCronFormat.FiveFields, zone, "dataset-one");

    private static DateTimeOffset Instant(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
}
