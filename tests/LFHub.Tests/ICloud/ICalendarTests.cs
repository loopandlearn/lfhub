using System.Text;
using System.Text.Json.Nodes;
using LFHub.Engine.State;
using LFHub.ICloud;

namespace LFHub.Tests.ICloud;

/// <summary>The calendar event's iCalendar text and its summary as LoopFollow builds it.</summary>
public sealed class ICalendarTests
{
    private static readonly DateTime Reading = new(2026, 12, 13, 18, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(12);

    private static TimeZoneInfo Zone(string id) => TimeZones.TryFind(id, out var zone) ? zone : throw new InvalidOperationException(id);

    private static List<string> Lines(string ics) => VCard.Unfold(ics);

    // MARK: Event

    [Fact]
    public void Event_HasTheFixedUid_TheReadingsTimesInTheZone_AndNoAlarm()
    {
        var device = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        var ics = ICalendar.Event(ICalendar.Uid(device), "120 →", Reading, Reading + StaleAfter, Zone("Europe/Stockholm"),
            Reading.AddSeconds(7));
        var lines = Lines(ics);

        Assert.Equal("BEGIN:VCALENDAR", lines[0]);
        Assert.Equal("END:VCALENDAR", lines[^1]);
        Assert.Contains("VERSION:2.0", lines);
        Assert.Contains("UID:lfhub-0f8fad5b-d9cb-469f-a165-70867728950e@lfhub", lines);
        Assert.Contains("DTSTART;TZID=Europe/Stockholm:20261213T190000", lines);
        Assert.Contains("DTEND;TZID=Europe/Stockholm:20261213T191200", lines);
        Assert.Contains("DTSTAMP:20261213T180007Z", lines);
        Assert.Contains("SUMMARY:120 →", lines);
        Assert.Contains("TRANSP:TRANSPARENT", lines);
        Assert.DoesNotContain(lines, l => l.Contains("VALARM", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.StartsWith("DTSTART", StringComparison.Ordinal) && l.EndsWith('Z'));
        Assert.Equal(1, lines.Count(l => l == "BEGIN:VEVENT"));
        Assert.EndsWith("\r\n", ics);
        Assert.DoesNotContain("\n", ics.Replace("\r\n", "", StringComparison.Ordinal));
        Assert.Equal("lfhub-0f8fad5b-d9cb-469f-a165-70867728950e.ics", ICalendar.ResourceName(device));
    }

    [Fact]
    public void Event_CarriesTheZonesObservances_InForceAndNext()
    {
        var lines = Lines(ICalendar.Event("u", "s", Reading, Reading + StaleAfter, Zone("Europe/Stockholm"), Reading));

        var zone = lines.SkipWhile(l => l != "BEGIN:VTIMEZONE").TakeWhile(l => l != "END:VTIMEZONE").ToList();
        Assert.Equal("TZID:Europe/Stockholm", zone[1]);
        Assert.Equal(
        [
            "BEGIN:STANDARD", "DTSTART:20261025T030000", "TZOFFSETFROM:+0200", "TZOFFSETTO:+0100", "END:STANDARD",
            "BEGIN:DAYLIGHT", "DTSTART:20270328T020000", "TZOFFSETFROM:+0100", "TZOFFSETTO:+0200", "END:DAYLIGHT",
        ], zone.Skip(2));
        // The zone comes before the event that names it.
        Assert.True(lines.IndexOf("END:VTIMEZONE") < lines.IndexOf("BEGIN:VEVENT"));
    }

    [Fact]
    public void Event_InSummerTime_StartsWithTheDaylightObservance()
    {
        var july = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        var lines = Lines(ICalendar.Event("u", "s", july, july + StaleAfter, Zone("America/New_York"), july));

        Assert.Contains("DTSTART;TZID=America/New_York:20260701T080000", lines);
        var zone = lines.SkipWhile(l => l != "BEGIN:VTIMEZONE").ToList();
        Assert.Equal(["BEGIN:DAYLIGHT", "DTSTART:20260308T020000", "TZOFFSETFROM:-0500", "TZOFFSETTO:-0400", "END:DAYLIGHT"],
            zone.Skip(2).Take(5));
        Assert.Equal(["BEGIN:STANDARD", "DTSTART:20261101T020000", "TZOFFSETFROM:-0400", "TZOFFSETTO:-0500", "END:STANDARD"],
            zone.Skip(7).Take(5));
    }

    [Theory]
    [InlineData("UTC", "+0000")]
    [InlineData("Etc/GMT-3", "+0300")]
    public void Event_InAZoneWithoutChanges_HasOneStandardObservance(string id, string offset)
    {
        var lines = Lines(ICalendar.Event("u", "s", Reading, Reading + StaleAfter, Zone(id), Reading));

        var zone = lines.SkipWhile(l => l != "BEGIN:VTIMEZONE").TakeWhile(l => l != "END:VTIMEZONE").Skip(2).ToList();
        Assert.Equal(["BEGIN:STANDARD", "DTSTART:19700101T000000", $"TZOFFSETFROM:{offset}", $"TZOFFSETTO:{offset}", "END:STANDARD"], zone);
        Assert.Contains(lines, l => l.StartsWith($"DTSTART;TZID={id}:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("2026-10-25T01:10:00Z", "20261025T011000Z", "20261025T012200Z")]
    [InlineData("2026-10-25T00:50:00Z", "20261025T005000Z", "20261025T010200Z")]
    public void Event_WhoseLocalTimesOccurTwice_IsWrittenInUtc_WithoutAZone(string reading, string start, string end)
    {
        var at = DateTime.Parse(reading, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal);
        var lines = Lines(ICalendar.Event("u", "s", at, at + StaleAfter, Zone("Europe/Stockholm"), at));

        Assert.Contains("DTSTART:" + start, lines);
        Assert.Contains("DTEND:" + end, lines);
        Assert.DoesNotContain("BEGIN:VTIMEZONE", lines);
        Assert.DoesNotContain(lines, l => l.Contains("TZID", StringComparison.Ordinal));
    }

    [Fact]
    public void Event_AroundTheSpringGap_KeepsItsZone()
    {
        // 01:55 CET to 03:07 CEST on the day clocks skip 02:00–03:00: both exist once.
        var at = new DateTime(2026, 3, 29, 0, 55, 0, DateTimeKind.Utc);
        var lines = Lines(ICalendar.Event("u", "s", at, at + StaleAfter, Zone("Europe/Stockholm"), at));

        Assert.Contains("DTSTART;TZID=Europe/Stockholm:20260329T015500", lines);
        Assert.Contains("DTEND;TZID=Europe/Stockholm:20260329T030700", lines);
        Assert.Contains("BEGIN:VTIMEZONE", lines);
    }

    [Fact]
    public void AnObservanceBefore1970_IsWrittenFrom1970_WithOneOffset()
    {
        // India's offset dates from 1945.
        var lines = Lines(ICalendar.Event("u", "s", Reading, Reading + StaleAfter, Zone("Asia/Kolkata"), Reading));

        var zone = lines.SkipWhile(l => l != "BEGIN:VTIMEZONE").TakeWhile(l => l != "END:VTIMEZONE").Skip(2).ToList();
        Assert.Equal(["BEGIN:STANDARD", "DTSTART:19700101T000000", "TZOFFSETFROM:+0530", "TZOFFSETTO:+0530", "END:STANDARD"], zone);
    }

    [Fact]
    public void Summary_IsEscaped_AndControlCharactersAreLeftOut()
    {
        var lines = Lines(ICalendar.Event("u", "a,b;c\\d\r\ne\u0007f\tg", Reading, Reading + StaleAfter, Zone("UTC"), Reading));

        Assert.Contains("SUMMARY:a\\,b\\;c\\\\d\\nef\tg", lines);
    }

    [Fact]
    public void LongLines_AreFoldedAt75Octets_NeverInsideACharacter()
    {
        var summary = string.Concat(Enumerable.Repeat("åäö→↘︎ 12,3 👍🏽 ", 20));
        var ics = ICalendar.Event("u", summary, Reading, Reading + StaleAfter, Zone("UTC"), Reading);

        foreach (var physical in ics.Split("\r\n"))
        {
            Assert.True(Encoding.UTF8.GetByteCount(physical) <= 75, physical);
            if (physical.Length > 0) Assert.False(char.IsHighSurrogate(physical[^1]), physical);
        }
        Assert.Contains("SUMMARY:" + summary.Replace(",", "\\,", StringComparison.Ordinal), Lines(ics));
    }

    // MARK: Summary

    private static ClientSettings Settings(bool mmol = false, string separator = ".", JsonObject? extra = null)
    {
        var json = new JsonObject
        {
            ["units"] = mmol ? "mmol/L" : "mg/dL",
            ["decimalSeparator"] = separator,
            ["timeZone"] = "Europe/Stockholm",
        };
        foreach (var (k, v) in extra ?? []) json[k] = v?.DeepClone();
        return ClientSettings.FromJson(json);
    }

    private static string Summary(WatchReading reading, double? cob = 23.6, string basal = "0.85", ClientSettings? settings = null)
    {
        var s = settings ?? Settings();
        return CalendarText.Summary(s.Calendar.Line1, s.Calendar.Line2, reading, cob, basal, s);
    }

    [Fact]
    public void Summary_WithTheDefaultLines_IsAsTheAppWritesIt()
    {
        // The first line keeps the space before the empty %MINAGO%.
        Assert.Equal("120 → +2 \nC:24 I:1.5 B:0.85", Summary(new WatchReading(Reading, 120, 2, "Flat", 1.46)));
    }

    [Fact]
    public void Summary_InMmol_UsesThePhonesSeparator()
    {
        var settings = Settings(mmol: true, separator: ",");

        Assert.Equal("6,7 ↘︎ -0,3 \nC:24 I:12 B:0,85",
            Summary(new WatchReading(Reading, 120, -5, "FortyFiveDown", 12.4), basal: "0,85", settings: settings));
    }

    [Fact]
    public void Summary_WritesNegativeNumbersWithThePhonesMinusSign()
    {
        var settings = Settings(mmol: true, separator: ",", extra: new JsonObject { ["minusSign"] = "\u2212" });

        Assert.Equal("6,7 ↘︎ \u22120,3 \nC:24 I:\u22120,4 B:0,85",
            Summary(new WatchReading(Reading, 120, -5, "FortyFiveDown", -0.4), basal: "0,85", settings: settings));
        // A missing direction stays the app's hyphen.
        Assert.StartsWith("120 - ", Summary(new WatchReading(Reading, 120, -1, null, 1),
            settings: Settings(extra: new JsonObject { ["minusSign"] = "\u2212" })), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-", "-")]
    [InlineData("\u2212", "\u2212")]
    [InlineData("--", "-")]
    [InlineData("\u2013", "-")]
    [InlineData("", "-")]
    [InlineData(null, "-")]
    public void MinusSign_TakesOnlyAHyphenOrTheMinusSign(string? given, string expected)
    {
        var json = new JsonObject();
        if (given is not null) json["minusSign"] = given;

        Assert.Equal(expected, ClientSettings.FromJson(json).MinusSign);
    }

    [Fact]
    public void TheContactImage_KeepsTheHyphen()
    {
        var settings = Settings(extra: new JsonObject { ["minusSign"] = "\u2212" });

        Assert.Equal("-5", WatchText.Delta(-5, settings));
    }

    [Fact]
    public void Summary_LeavesValuesTheHubDoesNotHaveEmpty()
    {
        // The app writes "+0", "0", "0" and "~" here; a missing direction is its "-".
        Assert.Equal("120 -  \nC: I: B:", Summary(new WatchReading(Reading, 120, null, null, null), cob: null, basal: ""));
    }

    [Fact]
    public void Summary_ShowsTheValue_WhereTheContactImageShowsHighOrLow()
    {
        Assert.StartsWith("400 ", Summary(new WatchReading(Reading, 400, 0, "Flat", 0)), StringComparison.Ordinal);
        Assert.StartsWith("39 ", Summary(new WatchReading(Reading, 39, 0, "Flat", 0)), StringComparison.Ordinal);
    }

    [Fact]
    public void Summary_LeavesMinAgoLoopAndOverrideEmpty()
    {
        var settings = Settings(extra: new JsonObject { ["watchLine1"] = "[%MINAGO%][%LOOP%][%OVERRIDE%] %BG%", ["watchLine2"] = "" });

        Assert.Equal("[][][] 120", Summary(new WatchReading(Reading, 120, 1, "Flat", 1), settings: settings));
    }

    [Theory]
    [InlineData("", "L1")]
    [InlineData("x", "L1")]
    [InlineData("👍🏽", "L1")]
    [InlineData("xy", "L1\nxy")]
    public void Summary_TakesTheSecondLine_WhenItIsLongerThanOneCharacter(string line2, string expected)
    {
        var settings = Settings(extra: new JsonObject { ["watchLine1"] = "L1", ["watchLine2"] = line2 });

        Assert.Equal(expected, Summary(new WatchReading(Reading, 120, 1, "Flat", 1), settings: settings));
    }

    [Fact]
    public void CalendarSettings_TakeTheAppsDefaults_AndTheChosenCalendar()
    {
        var none = ClientSettings.FromJson(new JsonObject()).Calendar;
        Assert.Equal(CalendarSettings.DefaultLine1, none.Line1);
        Assert.Equal(CalendarSettings.DefaultLine2, none.Line2);
        Assert.Null(none.Title);
        Assert.False(none.ICloud);

        var chosen = ClientSettings.FromJson(new JsonObject
        {
            ["calendarTitle"] = "Follow, BG",
            ["calendarSource"] = "icloud",
            ["watchLine1"] = "%BG%",
        }).Calendar;
        Assert.Equal("Follow, BG", chosen.Title);
        Assert.True(chosen.ICloud);
        Assert.Equal("%BG%", chosen.Line1);
        Assert.DoesNotContain("Follow", chosen.ToString(), StringComparison.Ordinal);

        Assert.False(ClientSettings.FromJson(new JsonObject { ["calendarTitle"] = "Work", ["calendarSource"] = "other" }).Calendar.ICloud);
        Assert.Null(ClientSettings.FromJson(new JsonObject { ["calendarTitle"] = "" }).Calendar.Title);
    }

    // MARK: Entry

    [Fact]
    public void Entry_EndsWhenTheReadingTurnsStale_AndIsStaleFromThen()
    {
        var settings = Settings();
        var reading = new WatchReading(Reading, 120, 2, "Flat", 1);

        var fresh = CalendarText.Entry(reading, 10, "1", settings, settings.Calendar, Reading.AddMinutes(11), StaleAfter);
        Assert.Equal(Reading, fresh.Start);
        Assert.Equal(Reading + StaleAfter, fresh.End);
        Assert.False(fresh.Stale);
        Assert.Equal("Europe/Stockholm", fresh.Zone.Id);
        Assert.True(CalendarText.Entry(reading, 10, "1", settings, settings.Calendar, Reading.AddMinutes(12), StaleAfter).Stale);
    }

    [Fact]
    public void EntryFingerprint_ChangesWithTheReadingAndTheLines_NotWithIobBetweenReadings()
    {
        var settings = Settings();
        var reading = new WatchReading(Reading, 120, 2, "Flat", 1);
        var first = CalendarText.Entry(reading, 10, "1", settings, settings.Calendar, Reading, StaleAfter);

        Assert.Equal(first.Fingerprint,
            CalendarText.Entry(reading with { Iob = 2 }, 30, "2", settings, settings.Calendar, Reading.AddMinutes(1), StaleAfter).Fingerprint);
        Assert.NotEqual(first.Fingerprint,
            CalendarText.Entry(reading with { At = Reading.AddMinutes(5) }, 10, "1", settings, settings.Calendar, Reading, StaleAfter).Fingerprint);
        var otherLine = Settings(extra: new JsonObject { ["watchLine1"] = "%BG%" });
        Assert.NotEqual(first.Fingerprint,
            CalendarText.Entry(reading, 10, "1", otherLine, otherLine.Calendar, Reading, StaleAfter).Fingerprint);
        Assert.DoesNotContain("120", first.ToString(), StringComparison.Ordinal);
    }
}
