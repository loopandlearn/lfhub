using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LFHub.Engine.State;

/// <summary>
/// When the looping app last completed a loop cycle (LastLoopTime.swift).
///
/// Trio uploads a devicestatus after every determination, also when the
/// determination could not be enacted on the pump, and stamps `pump.clock` with
/// the upload time. For Trio the cycle time is therefore the timestamp of
/// `openaps.enacted`: Trio re-sends its last enacted determination, so that
/// timestamp stays put while the pump cannot be reached. Trio enacts nothing
/// while the pump is suspended, so a suspended pump counts as not looping.
///
/// The enacted timestamp in Nightscout can trail a working loop: Trio's
/// devicestatus upload after an enact does not always reach Nightscout, and
/// cycles that need no pump change often leave the earlier enacted
/// determination in place. A temp basal or automatic bolus that Trio uploads
/// as a treatment shows that the pump was reached at that time, so for Trio
/// the latest such treatment also counts as a loop cycle (<see cref="TrioPumpDelivery"/>).
///
/// A determination that keeps the running temp basal and gives no bolus needs
/// nothing from the pump, so it often leaves no newer enacted time or
/// treatment behind. While the newest temp basal that Trio uploaded is within
/// its planned duration, such a determination also counts as a loop cycle
/// (<see cref="TrioIdleCycle"/>, <see cref="TrioCycleDuringTemp"/>). It does not
/// show that the pump was reached: a pump that cannot be reached shows Not
/// Looping once Trio needs a change from it or the temp basal's planned duration
/// is over. A determination that asks for a change counts only once an enacted
/// time or a treatment shows it. Trio uploads a temp basal set by hand like its
/// own and keeps uploading determinations while it runs, but enacts none, so
/// these determinations count only while Trio set the running temp basal
/// (<see cref="TrioSetTemp"/>).
///
/// `pump.clock` remains the cycle time when Trio leaves out `enacted` (open
/// loop), and for every other uploader. Loop records without `pump.clock` use
/// the loop timestamp.
/// </summary>
internal static partial class LastLoopTime
{
    private static bool IsTrio(JsonObject ds) => Swift.Str(ds, "device") == "Trio";

    private static JsonObject? OpenAps(JsonObject ds) => Swift.Obj(ds, "openaps");

    public static double? Resolve(JsonObject ds)
    {
        if (IsTrio(ds) && Swift.Obj(OpenAps(ds), "enacted") is { } enacted)
        {
            if (Swift.Bool(enacted, "received") == false) return null;
            if (Swift.IsoPrefix(Swift.Str(enacted, "timestamp")) is { } enactedTime) return enactedTime;
        }

        var pump = Swift.Obj(ds, "pump");
        if (Swift.Str(pump, "clock") is { } clock) return Swift.IsoPrefix(clock);
        if (Swift.Obj(ds, "loop") is { } loop) return Swift.IsoPrefix(Swift.Str(loop, "timestamp"));
        return null;
    }

    private static IEnumerable<(double Date, JsonObject Entry)> TrioEntries(IEnumerable<JsonObject> treatments, DateTime now)
    {
        var latest = Swift.Unix(now) + 60;
        foreach (var entry in treatments)
        {
            if (Swift.Str(entry, "enteredBy") != "Trio") continue;
            if (Swift.TreatmentDate(entry) is { } date && date <= latest) yield return (date, entry);
        }
    }

    /// The time of the newest temp basal or automatic bolus that Trio uploaded,
    /// ignoring entries dated more than a minute after <paramref name="now"/>.
    public static double? TrioPumpDelivery(IEnumerable<JsonObject> treatments, DateTime now)
    {
        double? newest = null;
        foreach (var (date, entry) in TrioEntries(treatments, now))
        {
            var counts = Swift.Str(entry, "eventType") switch
            {
                "Temp Basal" or "SMB" => true,
                "Correction Bolus" or "Bolus" => Swift.Bool(entry, "automatic") == true,
                _ => false,
            };
            if (counts && date > (newest ?? double.MinValue)) newest = date;
        }
        return newest;
    }

    /// The planned span of the newest temp basal that Trio uploaded, ignoring
    /// entries dated more than a minute after <paramref name="now"/>. Trio 1.0
    /// uploads a temp basal with its planned duration and shortens it once the
    /// next one starts or the pump is suspended.
    public static (double Start, double End)? TrioRunningTemp(IEnumerable<JsonObject> treatments, DateTime now)
    {
        (double Date, JsonObject Entry)? newest = null;
        foreach (var item in TrioEntries(treatments, now))
        {
            if (Swift.Str(item.Entry, "eventType") != "Temp Basal") continue;
            if (newest is null || item.Date > newest.Value.Date) newest = item;
        }
        if (newest is not { } temp || Swift.Dbl(temp.Entry, "duration") is not (> 0 and var minutes)) return null;
        return (temp.Date, temp.Date + minutes * 60);
    }

    /// The wordings oref uses for a determination that keeps the running temp basal.
    [GeneratedRegex(@"no temp required|temp -?[\d.]+ (~|>~|~<|&gt;~|~&lt;) req")]
    private static partial Regex KeepTempReason();

    /// The time of the Trio determination in <paramref name="ds"/> when it keeps the
    /// running temp basal and gives no bolus, or null. Its reason must use one of
    /// the wordings for keeping the temp, since Trio uploads a request to cancel
    /// the temp with the same rate and duration. Times more than a minute after
    /// <paramref name="now"/> give null.
    public static double? TrioIdleCycle(JsonObject ds, DateTime now)
    {
        if (!IsTrio(ds) || OpenAps(ds) is not { } openaps || Swift.Obj(openaps, "suggested") is not { } suggested)
            return null;
        if (Swift.Obj(openaps, "enacted") is { } enacted && Swift.Bool(enacted, "received") == false) return null;
        if ((Swift.Dbl(suggested, "units") ?? 0) > 0) return null;
        if ((Swift.Dbl(suggested, "duration") ?? 0) > 0) return null;
        if (Swift.Str(suggested, "reason") is not { } reason
            || !KeepTempReason().IsMatch(reason)
            || reason.Contains("cancel", StringComparison.OrdinalIgnoreCase)
            || Swift.IsoPrefix(Swift.Str(suggested, "timestamp")) is not { } time
            || time > Swift.Unix(now) + 60)
            return null;
        return time;
    }

    /// The time of the Trio determination in <paramref name="ds"/> when it asks for a temp basal, or null.
    public static double? TrioTempRequest(JsonObject ds)
    {
        if (!IsTrio(ds) || Swift.Obj(OpenAps(ds), "suggested") is not { } suggested
            || (Swift.Dbl(suggested, "duration") ?? 0) <= 0)
            return null;
        var at = suggested.ContainsKey("deliverAt") ? suggested["deliverAt"] : suggested["timestamp"];
        return Swift.IsoPrefix(Swift.Str(at));
    }

    /// The time of Trio's enacted determination in <paramref name="ds"/>, or null.
    public static double? TrioEnactedTime(JsonObject ds)
    {
        if (!IsTrio(ds) || Swift.Obj(OpenAps(ds), "enacted") is not { } enacted
            || Swift.Bool(enacted, "received") == false)
            return null;
        return Swift.IsoPrefix(Swift.Str(enacted, "timestamp"));
    }

    /// Whether Trio set the temp basal that started at <paramref name="start"/>: Trio
    /// has enacted a determination since then, or the temp basal started within 15
    /// seconds after a determination that asked for one.
    public static bool TrioSetTemp(double start, double? enacted, double? request)
    {
        if (enacted is { } e && e >= start) return true;
        if (request is { } r && start >= r && start - r <= 15) return true;
        return false;
    }

    /// <paramref name="idleCycle"/> when it ran while <paramref name="runningTemp"/> was
    /// planned to run and Trio set that temp basal, otherwise null.
    public static double? TrioCycleDuringTemp(double? idleCycle, (double Start, double End)? runningTemp,
        double? enacted, double? request)
    {
        if (idleCycle is not { } idle || runningTemp is not { } temp
            || idle < temp.Start || idle >= temp.End
            || !TrioSetTemp(temp.Start, enacted, request))
            return null;
        return idle;
    }
}
