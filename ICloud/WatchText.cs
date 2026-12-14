using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LFHub.Engine.Alarms;
using LFHub.Engine.State;

namespace LFHub.ICloud;

/// <summary>The latest reading as the contact images show it; times in UTC.</summary>
/// <param name="Delta">mg/dL from the reading before; null without one.</param>
public sealed record WatchReading(DateTime At, int Sgv, int? Delta, string? Direction, double? Iob);

/// <summary>LoopFollow's ContactIncludeOption.</summary>
public enum ContactInclude
{
    Off,
    /// Shown below the value in the card named by its target.
    Include,
    /// A card of its own.
    Separate,
}

/// <summary>
/// The contact-trick settings as LoopFollow stores them (Storage.swift: contactTrend,
/// contactDelta, contactIOB, their targets, contactBackgroundColor, contactTextColor,
/// contactColorMode, highLine, lowLine), plus <c>contactNames</c>, the card names the app itself
/// writes to. Missing or mistyped keys take LoopFollow's defaults.
/// </summary>
public sealed record ContactSettings
{
    public static readonly ContactSettings Default = new();

    /// LoopFollow's ContactType raw values, in its order.
    public static readonly string[] CardTypes = ["BG", "Trend", "Delta", "IOB"];

    public ContactInclude Trend { get; init; }
    public ContactInclude Delta { get; init; }
    public ContactInclude Iob { get; init; }
    public string TrendTarget { get; init; } = "BG";
    public string DeltaTarget { get; init; } = "BG";
    public string IobTarget { get; init; } = "BG";
    /// Black unless set.
    public uint Background { get; init; }
    public uint Text { get; init; } = 0xFFFFFF;
    /// "Dynamic": the BG card's text is green, yellow at or above <see cref="HighLine"/>, red at or below <see cref="LowLine"/>.
    public bool Dynamic { get; init; }
    /// mg/dL.
    public double HighLine { get; init; } = 180;
    /// mg/dL.
    public double LowLine { get; init; } = 70;

    /// <summary>
    /// Per card type, the name of the card to write: LoopFollow's "&lt;app name&gt; - &lt;type&gt;". A name
    /// that does not end in " - " and its own type, or has nothing before that, is left out, so no
    /// other contact can be named.
    /// </summary>
    public IReadOnlyDictionary<string, string> Names { get; init; } = new Dictionary<string, string>();

    /// ContactColorOption as UIColor draws it.
    internal static readonly Dictionary<string, uint> Colors = new()
    {
        ["red"] = 0xFF0000,
        ["blue"] = 0x0000FF,
        ["cyan"] = 0x00FFFF,
        ["green"] = 0x00FF00,
        ["yellow"] = 0xFFFF00,
        ["orange"] = 0xFF8000,
        ["purple"] = 0x800080,
        ["white"] = 0xFFFFFF,
        ["black"] = 0x000000,
    };

    /// UIColor.systemGreen, systemYellow and systemRed (light appearance).
    internal const uint DynamicGreen = 0x34C759, DynamicYellow = 0xFFCC00, DynamicRed = 0xFF3B30;

    private const int MaxNameLength = 128;

    public static ContactSettings FromJson(JsonObject json)
    {
        var d = Default;
        var names = new Dictionary<string, string>();
        if (json["contactNames"] is JsonObject given)
            foreach (var type in CardTypes)
                if (Swift.Str(given, type) is { } name && IsCardName(name, type))
                    names[type] = name;

        return new ContactSettings
        {
            Trend = Include(json, "contactTrend"),
            Delta = Include(json, "contactDelta"),
            Iob = Include(json, "contactIOB"),
            TrendTarget = Target(json, "contactTrendTarget"),
            DeltaTarget = Target(json, "contactDeltaTarget"),
            IobTarget = Target(json, "contactIOBTarget"),
            Background = Swift.Str(json, "contactBackgroundColor") is { } bg && Colors.TryGetValue(bg, out var b) ? b : d.Background,
            Text = Swift.Str(json, "contactTextColor") is { } tc && Colors.TryGetValue(tc, out var t) ? t : d.Text,
            Dynamic = Swift.Str(json, "contactColorMode") == "Dynamic",
            HighLine = Swift.Dbl(json["highLine"]) ?? d.HighLine,
            LowLine = Swift.Dbl(json["lowLine"]) ?? d.LowLine,
            Names = names,
        };
    }

    /// <summary>
    /// A name LoopFollow could have written for <paramref name="type"/>: something, then " - " and the type.
    /// </summary>
    public static bool IsCardName(string name, string type) =>
        name.Length <= MaxNameLength &&
        name.EndsWith(" - " + type, StringComparison.Ordinal) &&
        name.Length > type.Length + 3 &&
        !string.IsNullOrWhiteSpace(name[..^(type.Length + 3)]) &&
        !name.Any(char.IsControl);

    private static ContactInclude Include(JsonObject json, string key) => Swift.Str(json, key) switch
    {
        "Include" => ContactInclude.Include,
        "Separate" => ContactInclude.Separate,
        _ => ContactInclude.Off,
    };

    private static string Target(JsonObject json, string key) =>
        Swift.Str(json, key) is { } t && CardTypes.Contains(t) ? t : "BG";
}

/// <summary>One card to write: its type, the name to find it by, and the image it should show.</summary>
public sealed record ContactCard(string Type, string Name, ContactFrame Frame)
{
    /// <summary>Identifies what the image shows, so an unchanged card is not written again.</summary>
    public string Fingerprint { get; } = MakeFingerprint(Name, Frame);

    private static string MakeFingerprint(string name, ContactFrame f)
    {
        var text = string.Join('\u001F', name, f.Stale ? "" : f.Primary, f.Stale ? "" : string.Join('\u001E', f.Extras),
            f.Background.ToString(CultureInfo.InvariantCulture), f.PrimaryColor.ToString(CultureInfo.InvariantCulture),
            f.TextColor.ToString(CultureInfo.InvariantCulture), f.Time, f.Stale ? "stale" : "fresh");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }
}

/// <summary>
/// The texts and colours of the contact images, as LoopFollow builds them in BGData and
/// ContactImageUpdater: the BG as the app shows it ("LOW"/"HIGH" beyond the meter's range),
/// the direction arrow, the change with its sign and the loop's IOB.
/// </summary>
public static class WatchText
{
    /// <summary>
    /// The cards the device's settings ask for, each with its image: BG always, Trend, Delta and IOB when
    /// set to Separate, for each type whose name the app uploaded. A stale reading (at least
    /// <paramref name="staleAfter"/> old) gives stale images that show no value.
    /// </summary>
    public static IReadOnlyList<ContactCard> Cards(WatchReading reading, ClientSettings settings, ContactSettings contact,
        DateTime nowUtc, TimeSpan staleAfter)
    {
        var stale = nowUtc - reading.At >= staleAfter;
        settings = settings with { DecimalSeparator = Separator(settings) };
        var values = new Dictionary<string, string>
        {
            ["BG"] = Bg(reading.Sgv, settings),
            ["Trend"] = Arrow(reading.Direction),
            ["Delta"] = reading.Delta is { } delta ? Delta(delta, settings) : "",
            ["IOB"] = reading.Iob is { } iob ? Iob(iob, settings) : "",
        };
        // The image font has only the plain space, and iOS puts a narrow no-break space before AM/PM.
        var time = string.Concat(Swift.FormatTime(TimeZoneInfo.ConvertTimeFromUtc(reading.At, settings.TimeZone), settings.TimeFormat)
            .Select(c => char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator ? ' ' : c));

        var cards = new List<ContactCard>();
        foreach (var type in Wanted(contact))
        {
            if (!contact.Names.TryGetValue(type, out var name)) continue;

            var extras = new List<string>();
            if (contact.Trend == ContactInclude.Include && contact.TrendTarget == type) extras.Add(values["Trend"]);
            if (contact.Delta == ContactInclude.Include && contact.DeltaTarget == type) extras.Add(values["Delta"]);
            if (contact.Iob == ContactInclude.Include && contact.IobTarget == type) extras.Add(values["IOB"]);

            var color = type == "BG" && contact.Dynamic ? DynamicColor(reading.Sgv, contact) : contact.Text;
            cards.Add(new ContactCard(type, name, new ContactFrame(
                stale ? "" : values[type],
                stale ? [] : extras,
                contact.Background,
                color,
                contact.Text,
                time,
                stale)));
        }
        return cards;
    }

    /// <summary>The card types the settings ask for: BG always, Trend, Delta and IOB when set to Separate.</summary>
    public static IEnumerable<string> Wanted(ContactSettings contact) => ContactSettings.CardTypes.Where(type => (type switch
    {
        "Trend" => contact.Trend,
        "Delta" => contact.Delta,
        "IOB" => contact.Iob,
        _ => ContactInclude.Separate,
    }) == ContactInclude.Separate);

    /// <summary>The card types the settings ask for that have no usable name, so no card is written for them.</summary>
    public static IReadOnlyList<string> Unnamed(ContactSettings contact) =>
        Wanted(contact).Where(type => !contact.Names.ContainsKey(type)).ToList();

    /// ContactColorMode.textColor: the raw mg/dL against highLine and lowLine.
    internal static uint DynamicColor(int mgdl, ContactSettings contact) =>
        mgdl >= contact.HighLine ? ContactSettings.DynamicYellow
        : mgdl <= contact.LowLine ? ContactSettings.DynamicRed
        : ContactSettings.DynamicGreen;

    /// BGData's bgText: LOW and HIGH beyond the meter's range, else Localizer.toDisplayUnits.
    internal static string Bg(int mgdl, ClientSettings settings) =>
        mgdl <= AlarmEvaluator.MinDisplayGlucose ? "LOW"
        : mgdl >= AlarmEvaluator.MaxDisplayGlucose ? "HIGH"
        : Units(mgdl, settings);

    /// BGData's deltaText: a sign for zero and up, then Localizer.toDisplayUnits.
    internal static string Delta(int mgdl, ClientSettings settings) =>
        (mgdl < 0 ? "" : "+") + Units(mgdl, settings);

    /// InsulinMetric.formattedValue: one decimal below 10 U, none from 10 U.
    internal static string Iob(double units, ClientSettings settings) =>
        Swift.FormatDecimal(units, Math.Abs(units) >= 10 ? 0 : 1, 0, Separator(settings));

    /// <summary>
    /// The phone's decimal separator when it is "," and "." otherwise: the contact font has only these
    /// two, and a separator it cannot draw would join the digits into another number.
    /// </summary>
    internal static string Separator(ClientSettings settings) => settings.DecimalSeparator == "," ? "," : ".";

    /// MainViewController.bgDirectionGraphic, without the text-style variation selector; nothing without a direction.
    internal static string Arrow(string? direction) =>
        direction is null ? "" : AlarmEvaluator.DirectionArrow(direction).Replace("\uFE0E", "", StringComparison.Ordinal);

    /// Localizer.toDisplayUnits: mg/dL whole, mmol/L with one decimal in the phone's separator.
    private static string Units(int mgdl, ClientSettings settings) => settings.Mmol
        ? Swift.FormatDecimal(mgdl * AlarmEvaluator.MgdlToMmol, 1, 1, Separator(settings))
        : Swift.FormatDecimal(mgdl, 0, 0, Separator(settings));
}
