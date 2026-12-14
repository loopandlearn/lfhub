using System.Globalization;
using System.Text;
using NodaTime;

namespace LFHub.ICloud;

/// <summary>
/// The hub's calendar event as iCalendar (RFC 5545): one VEVENT with a fixed UID, its start and
/// end in the phone's zone with that zone's VTIMEZONE, the two watch lines as its summary, free
/// time (TRANSP:TRANSPARENT) and no alarm. Times carry a TZID: the phone's Calendar shows an
/// extra "(GMT)" line for an event in UTC.
/// </summary>
public static class ICalendar
{
    public const string ProductId = "-//LoopFollow Hub//Calendar//EN";

    /// <summary>The UID of the device's event: <c>lfhub-&lt;device id&gt;@lfhub</c>.</summary>
    public static string Uid(Guid deviceId) => $"lfhub-{deviceId:D}@lfhub";

    /// <summary>The name of the device's event in its calendar.</summary>
    public static string ResourceName(Guid deviceId) => $"lfhub-{deviceId:D}.ics";

    /// <summary>
    /// The event, folded and with CRLF line ends. Times are UTC and written in <paramref name="zone"/>;
    /// when the local start or end occurs twice or not at all there (a daylight saving change),
    /// both are written in UTC and no VTIMEZONE is sent.
    /// </summary>
    public static string Event(string uid, string summary, DateTime startUtc, DateTime endUtc, TimeZoneInfo zone, DateTime stampUtc)
    {
        var tzid = zone.Id;
        var local = IsUnambiguous(startUtc, zone) && IsUnambiguous(endUtc, zone);
        var lines = new List<string>
        {
            "BEGIN:VCALENDAR",
            "VERSION:2.0",
            "PRODID:" + ProductId,
            "CALSCALE:GREGORIAN",
        };
        if (local) lines.AddRange(TimeZone(zone, startUtc));
        lines.AddRange(
        [
            "BEGIN:VEVENT",
            "UID:" + Text(uid),
            "DTSTAMP:" + Utc(stampUtc),
            local ? $"DTSTART;TZID={Param(tzid)}:{Local(startUtc, zone)}" : "DTSTART:" + Utc(startUtc),
            local ? $"DTEND;TZID={Param(tzid)}:{Local(endUtc, zone)}" : "DTEND:" + Utc(endUtc),
            "SUMMARY:" + Text(summary),
            "TRANSP:TRANSPARENT",
            "END:VEVENT",
            "END:VCALENDAR",
        ]);
        return VCard.Fold(lines);
    }

    /// <summary>
    /// The VTIMEZONE of <paramref name="zone"/> around <paramref name="atUtc"/>: the observance in
    /// force then and the next one, from the tz database. A zone the database does not know is
    /// written with its offset at that time alone.
    /// </summary>
    internal static List<string> TimeZone(TimeZoneInfo zone, DateTime atUtc)
    {
        var lines = new List<string> { "BEGIN:VTIMEZONE", "TZID:" + Param(zone.Id) };
        var tz = DateTimeZoneProviders.Tzdb.GetZoneOrNull(zone.Id);
        if (tz is null)
        {
            var offset = zone.GetUtcOffset(DateTime.SpecifyKind(atUtc, DateTimeKind.Utc));
            lines.AddRange(Observance(zone.IsDaylightSavingTime(DateTime.SpecifyKind(atUtc, DateTimeKind.Utc)), null, offset, offset));
        }
        else
        {
            var now = tz.GetZoneInterval(Instant.FromDateTimeUtc(DateTime.SpecifyKind(atUtc, DateTimeKind.Utc)));
            if (now.HasStart)
            {
                var before = tz.GetZoneInterval(now.Start - Duration.FromTicks(1));
                lines.AddRange(Observance(now.Savings != Offset.Zero, now.Start.ToDateTimeUtc() + before.WallOffset.ToTimeSpan(),
                    before.WallOffset.ToTimeSpan(), now.WallOffset.ToTimeSpan()));
            }
            else
                lines.AddRange(Observance(now.Savings != Offset.Zero, null, now.WallOffset.ToTimeSpan(), now.WallOffset.ToTimeSpan()));
            if (now.HasEnd)
            {
                var next = tz.GetZoneInterval(now.End);
                lines.AddRange(Observance(next.Savings != Offset.Zero, now.End.ToDateTimeUtc() + now.WallOffset.ToTimeSpan(),
                    now.WallOffset.ToTimeSpan(), next.WallOffset.ToTimeSpan()));
            }
        }
        lines.Add("END:VTIMEZONE");
        return lines;
    }

    /// Whether the local time of <paramref name="utc"/> in the zone maps back to that one instant.
    internal static bool IsUnambiguous(DateTime utc, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        return DateTimeZoneProviders.Tzdb.GetZoneOrNull(zone.Id) is { } tz
            ? tz.MapLocal(LocalDateTime.FromDateTime(local)).Count == 1
            : !zone.IsAmbiguousTime(local) && !zone.IsInvalidTime(local);
    }

    private static readonly DateTime Epoch = new(1970, 1, 1);

    /// <summary>
    /// One STANDARD or DAYLIGHT observance; its start is local time in the offset it changes from.
    /// An onset before 1970, or an offset with seconds, is written from 1970 with the offset it
    /// changes to alone, in whole minutes.
    /// </summary>
    private static IEnumerable<string> Observance(bool daylight, DateTime? startLocal, TimeSpan from, TimeSpan to)
    {
        if (startLocal is null || startLocal < Epoch || from.Seconds != 0 || to.Seconds != 0)
        {
            startLocal = null;
            to = TimeSpan.FromMinutes(Math.Round(to.TotalMinutes));
            from = to;
        }
        var kind = daylight ? "DAYLIGHT" : "STANDARD";
        return
        [
            "BEGIN:" + kind,
            "DTSTART:" + (startLocal is { } start ? Stamp(start) : "19700101T000000"),
            "TZOFFSETFROM:" + OffsetText(from),
            "TZOFFSETTO:" + OffsetText(to),
            "END:" + kind,
        ];
    }

    internal static string OffsetText(TimeSpan offset)
    {
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var abs = offset.Duration();
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{abs.Hours + abs.Days * 24:00}{abs.Minutes:00}");
    }

    private static string Local(DateTime utc, TimeZoneInfo zone) =>
        Stamp(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone));

    private static string Utc(DateTime utc) => Stamp(utc) + "Z";

    private static string Stamp(DateTime t) => t.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);

    /// <summary>
    /// A TEXT value: backslashes, commas, semicolons and line breaks escaped, other control
    /// characters but the tab left out.
    /// </summary>
    internal static string Text(string text)
    {
        var clean = new StringBuilder(text.Length);
        foreach (var c in text.Replace("\r\n", "\n", StringComparison.Ordinal))
            if (c is '\n' or '\t' || !char.IsControl(c))
                clean.Append(c);
        return VCard.Escape(clean.ToString());
    }

    /// A parameter value, quoted when it holds a character that ends one.
    private static string Param(string value)
    {
        var clean = new string(value.Where(c => c != '"' && !char.IsControl(c)).ToArray());
        return clean.IndexOfAny([':', ';', ',']) >= 0 ? $"\"{clean}\"" : clean;
    }
}
