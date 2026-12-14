using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LFHub.Engine.Alarms;
using LFHub.Engine.State;

namespace LFHub.ICloud;

/// <summary>
/// The calendar-trick settings as LoopFollow stores them (Storage.swift: watchLine1, watchLine2),
/// plus what the app computes from the calendar the user chose: its title (<c>calendarTitle</c>,
/// EKCalendar.title, missing when none is chosen) and whether it lies in iCloud
/// (<c>calendarSource</c>, "icloud" or "other"). The title is the user's own text and is never logged.
/// </summary>
public sealed record CalendarSettings
{
    public static readonly CalendarSettings Default = new();

    public const string DefaultLine1 = "%BG% %DIRECTION% %DELTA% %MINAGO%";
    public const string DefaultLine2 = "C:%COB% I:%IOB% B:%BASAL%";

    public string Line1 { get; init; } = DefaultLine1;
    public string Line2 { get; init; } = DefaultLine2;
    public string? Title { get; init; }
    /// The chosen calendar lies in iCloud, the only place the hub can write it.
    public bool ICloud { get; init; }

    public static CalendarSettings FromJson(JsonObject json) => new()
    {
        Line1 = Swift.Str(json, "watchLine1") ?? DefaultLine1,
        Line2 = Swift.Str(json, "watchLine2") ?? DefaultLine2,
        Title = Swift.Str(json, "calendarTitle") is { Length: > 0 } title ? title : null,
        ICloud = Swift.Str(json, "calendarSource") == "icloud",
    };

    /// Leaves out the templates and the title.
    public override string ToString() => $"CalendarSettings {{ ICloud = {ICloud} }}";
}

/// <summary>What the device's calendar event should be: in which calendar, what it says and when.</summary>
/// <param name="Title">The calendar's title; null when the app has none chosen.</param>
/// <param name="ICloud">The chosen calendar lies in iCloud.</param>
/// <param name="Start">The reading's time, UTC.</param>
/// <param name="End">The time the reading turns stale, UTC.</param>
/// <param name="Stale">The reading is stale: the event is removed.</param>
public sealed record CalendarEntry(string? Title, bool ICloud, string Summary, DateTime Start, DateTime End, TimeZoneInfo Zone,
    bool Stale)
{
    /// <summary>
    /// Identifies the reading, the templates, the calendar, the zone and the units, so the event
    /// is written once per reading: a value that changes between readings (IOB, COB, basal) waits for the next.
    /// </summary>
    public string Fingerprint { get; init; } = "";

    /// Identifies the calendar chosen, so a calendar not found is looked for again when the choice changes.
    public string CalendarKey => (ICloud ? "icloud:" : "other:") + Title;

    /// Leaves out the title and the summary.
    public override string ToString() => $"CalendarEntry {{ ICloud = {ICloud}, Stale = {Stale} }}";
}

/// <summary>
/// The calendar event's text as LoopFollow builds it in MainViewController.processCalendarUpdates:
/// watchLine1, and watchLine2 on a line of its own when it is longer than one character, with the
/// variables replaced in the app's order. %MINAGO%, %LOOP% and %OVERRIDE% are empty on the hub,
/// and so is a value the hub does not have (the delta before a second reading, IOB, COB, basal).
/// </summary>
public static class CalendarText
{
    /// <summary>What the device's event should be for <paramref name="reading"/>.</summary>
    /// <param name="cob">The loop's COB; null when unknown.</param>
    /// <param name="basal">The basal as LoopFollow shows it (Storage.lastBasal); empty when unknown.</param>
    public static CalendarEntry Entry(WatchReading reading, double? cob, string basal, ClientSettings settings,
        CalendarSettings calendar, DateTime nowUtc, TimeSpan staleAfter)
    {
        var summary = Summary(calendar.Line1, calendar.Line2, reading, cob, basal, settings);
        var key = string.Join('\u001F', calendar.Line1, calendar.Line2, calendar.ICloud ? "icloud" : "other", calendar.Title ?? "",
            settings.TimeZone.Id, settings.Mmol ? "mmol" : "mgdl", settings.DecimalSeparator, settings.MinusSign,
            reading.At.Ticks.ToString(CultureInfo.InvariantCulture));
        return new CalendarEntry(calendar.Title, calendar.ICloud, summary, reading.At, reading.At + staleAfter, settings.TimeZone,
            nowUtc - reading.At >= staleAfter)
        {
            Fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32],
        };
    }

    /// <summary>The event's title, as the app replaces the variables in watchLine1 and watchLine2.</summary>
    public static string Summary(string line1, string line2, WatchReading reading, double? cob, string basal,
        ClientSettings settings)
    {
        var separator = settings.DecimalSeparator;
        // NumberFormatter writes the locale's minus sign.
        string Signed(string number) => number.StartsWith('-') ? settings.MinusSign + number[1..] : number;
        var title = line1;
        if (new StringInfo(line2).LengthInTextElements > 1) title += "\n" + line2;
        return title
            .Replace("%BG%", Signed(Units(reading.Sgv, settings.Mmol, separator)), StringComparison.Ordinal)
            .Replace("%DIRECTION%", Direction(reading.Direction), StringComparison.Ordinal)
            .Replace("%DELTA%", reading.Delta is { } delta ? (delta < 0 ? "" : "+") + Signed(Units(delta, settings.Mmol, separator)) : "",
                StringComparison.Ordinal)
            .Replace("%OVERRIDE%", "", StringComparison.Ordinal)
            .Replace("%LOOP%", "", StringComparison.Ordinal)
            .Replace("%MINAGO%", "", StringComparison.Ordinal)
            .Replace("%IOB%", reading.Iob is { } iob ? Signed(Swift.FormatDecimal(iob, Math.Abs(iob) >= 10 ? 0 : 1, 0, separator)) : "",
                StringComparison.Ordinal)
            .Replace("%COB%", cob is { } c ? Signed(Swift.FormatDecimal(c, 0, 0, separator)) : "", StringComparison.Ordinal)
            .Replace("%BASAL%", basal, StringComparison.Ordinal);
    }

    /// MainViewController.bgDirectionGraphic(direction ?? ""): "-" for none or one it does not know.
    internal static string Direction(string? direction) => AlarmEvaluator.DirectionArrow(direction ?? "");

    /// Localizer.toDisplayUnits: mg/dL whole, mmol/L with one decimal, in the phone's separator.
    internal static string Units(int mgdl, bool mmol, string separator) => mmol
        ? Swift.FormatDecimal(mgdl * AlarmEvaluator.MgdlToMmol, 1, 1, separator)
        : Swift.FormatDecimal(mgdl, 0, 0, separator);
}
