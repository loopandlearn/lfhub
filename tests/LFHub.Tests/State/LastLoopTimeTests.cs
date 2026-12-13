using System.Text.Json.Nodes;
using LFHub.Engine.State;

namespace LFHub.Tests.State;

/// The loop time LastLoopTime.swift reads for Trio and other uploaders (LastLoopTimeTests.swift).
public class LastLoopTimeTests
{
    private const string EnactedAt = "2026-12-03T10:00:04.512Z";
    private const string SuggestedAt = "2026-12-03T10:30:01.208Z";
    private const string UploadedAt = "2026-12-03T10:30:05.871Z";
    private static readonly DateTime Now = new(2026, 12, 3, 10, 40, 0, DateTimeKind.Utc);

    private static double S(string iso) => Swift.IsoPrefix(iso)!.Value;

    private static JsonObject Enacted(string timestamp, bool? received = true)
    {
        var e = new JsonObject { ["deliverAt"] = "2026-12-03T10:00:00.950Z", ["timestamp"] = timestamp, ["rate"] = 0.8, ["duration"] = 30.0 };
        if (received is { } r) e["received"] = r;
        return e;
    }

    private static JsonObject TrioStatus(JsonObject? enacted = null, bool suspended = false, string? clock = null, string device = "Trio")
    {
        var openaps = new JsonObject
        {
            ["suggested"] = new JsonObject { ["deliverAt"] = SuggestedAt, ["timestamp"] = SuggestedAt, ["bg"] = 110.0, ["rate"] = 0.8, ["duration"] = 30.0 },
        };
        if (enacted is not null) openaps["enacted"] = enacted;
        return new JsonObject
        {
            ["device"] = device,
            ["openaps"] = openaps,
            ["pump"] = new JsonObject
            {
                ["status"] = new JsonObject { ["status"] = suspended ? "suspended" : "normal", ["suspended"] = suspended, ["bolusing"] = false },
                ["clock"] = clock ?? UploadedAt,
            },
        };
    }

    [Fact]
    public void Trio_UsesTheEnactedTime() =>
        Assert.Equal(S(EnactedAt), LastLoopTime.Resolve(TrioStatus(Enacted(EnactedAt))));

    [Fact]
    public void Trio_UploadsAfterAMissedPump_KeepTheOldEnactedTime() =>
        Assert.Equal(S(EnactedAt), LastLoopTime.Resolve(TrioStatus(Enacted(EnactedAt), clock: "2026-12-03T11:30:05.000Z")));

    [Fact]
    public void Trio_WithoutEnacted_UsesThePumpClock() =>
        Assert.Equal(S(UploadedAt), LastLoopTime.Resolve(TrioStatus()));

    [Fact]
    public void Trio_Suspended_KeepsTheOldEnactedTime() =>
        Assert.Equal(S(EnactedAt), LastLoopTime.Resolve(TrioStatus(Enacted(EnactedAt), suspended: true)));

    [Fact]
    public void Trio_EnactedNotReceived_GivesNoLoopTime() =>
        Assert.Null(LastLoopTime.Resolve(TrioStatus(Enacted(EnactedAt, received: false))));

    [Fact]
    public void Trio_EnactedWithoutReceived_UsesItsTimestamp() =>
        Assert.Equal(S(EnactedAt), LastLoopTime.Resolve(TrioStatus(Enacted(EnactedAt, received: null))));

    [Fact]
    public void Trio_EnactedWithoutTimestamp_UsesThePumpClock() =>
        Assert.Equal(S(UploadedAt), LastLoopTime.Resolve(TrioStatus(new JsonObject { ["rate"] = 0.8, ["received"] = true })));

    [Fact]
    public void OtherOpenApsUploaders_UseThePumpClock() =>
        Assert.Equal(S(UploadedAt), LastLoopTime.Resolve(TrioStatus(Enacted(EnactedAt), device: "openaps://AndroidAPS")));

    [Fact]
    public void Loop_UsesThePumpClock() =>
        Assert.Equal(S("2026-12-03T10:30:00Z"), LastLoopTime.Resolve(new JsonObject
        {
            ["device"] = "loop://iPhone",
            ["loop"] = new JsonObject { ["timestamp"] = "2026-12-03T10:29:00Z" },
            ["pump"] = new JsonObject { ["clock"] = "2026-12-03T10:30:00Z" },
        }));

    [Fact]
    public void Loop_WithoutPumpClock_UsesTheLoopTimestamp() =>
        Assert.Equal(S("2026-12-03T10:29:00Z"), LastLoopTime.Resolve(new JsonObject
        {
            ["device"] = "loop://iPhone",
            ["loop"] = new JsonObject { ["timestamp"] = "2026-12-03T10:29:00Z" },
            ["pump"] = new JsonObject { ["reservoir"] = 120.0 },
        }));

    [Fact]
    public void NeitherPumpClockNorLoop_GivesNoLoopTime() =>
        Assert.Null(LastLoopTime.Resolve(new JsonObject
        {
            ["device"] = "Trio",
            ["openaps"] = new JsonObject { ["suggested"] = new JsonObject { ["deliverAt"] = SuggestedAt } },
        }));

    private static JsonObject Treatment(string eventType, string at, string enteredBy = "Trio", bool? automatic = null)
    {
        var e = new JsonObject { ["eventType"] = eventType, ["created_at"] = at, ["enteredBy"] = enteredBy };
        if (automatic is { } a) e["automatic"] = a;
        return e;
    }

    [Fact]
    public void NewestTrioTempBasalOrSmb_IsThePumpDelivery() =>
        Assert.Equal(S("2026-12-03T10:35:00.000Z"), LastLoopTime.TrioPumpDelivery(
        [
            Treatment("Temp Basal", "2026-12-03T10:20:00.000Z"),
            Treatment("SMB", "2026-12-03T10:35:00.000Z"),
            Treatment("Temp Basal", "2026-12-03T10:30:00.000Z"),
        ], Now));

    [Fact]
    public void AutomaticBolusesCount_ManualBolusesDoNot()
    {
        Assert.Equal(S("2026-12-03T10:35:00.000Z"),
            LastLoopTime.TrioPumpDelivery([Treatment("Correction Bolus", "2026-12-03T10:35:00.000Z", automatic: true)], Now));
        Assert.Null(LastLoopTime.TrioPumpDelivery([Treatment("Bolus", "2026-12-03T10:35:00.000Z")], Now));
    }

    [Fact]
    public void OtherUploadersAndEventTypes_DoNotCount() =>
        Assert.Null(LastLoopTime.TrioPumpDelivery(
        [
            Treatment("Temp Basal", "2026-12-03T10:35:00.000Z", enteredBy: "loop://iPhone"),
            Treatment("Profile Switch", "2026-12-03T10:36:00.000Z"),
            Treatment("Carb Correction", "2026-12-03T10:37:00.000Z"),
        ], Now));

    [Fact]
    public void FutureTreatments_DoNotCount() =>
        Assert.Equal(S("2026-12-03T10:30:00.000Z"), LastLoopTime.TrioPumpDelivery(
        [
            Treatment("Temp Basal", "2026-12-03T10:30:00.000Z"),
            Treatment("Temp Basal", "2161-05-04T23:10:26.570Z"),
        ], Now));

    private static JsonObject TempBasal(string at, double? minutes)
    {
        var e = new JsonObject { ["eventType"] = "Temp Basal", ["created_at"] = at, ["enteredBy"] = "Trio", ["rate"] = 0.0 };
        if (minutes is { } m) e["duration"] = m;
        return e;
    }

    [Fact]
    public void NewestTrioTempBasal_GivesTheRunningTempSpan()
    {
        var span = LastLoopTime.TrioRunningTemp(
        [
            TempBasal("2026-12-03T09:50:00.000Z", 5),
            TempBasal("2026-12-03T09:55:00.000Z", 90),
            Treatment("SMB", "2026-12-03T10:00:00.000Z"),
        ], Now);
        Assert.Equal((S("2026-12-03T09:55:00.000Z"), S("2026-12-03T11:25:00.000Z")), span);
    }

    [Fact]
    public void TempBasalWithoutDuration_GivesNoRunningTemp()
    {
        Assert.Null(LastLoopTime.TrioRunningTemp([TempBasal("2026-12-03T09:55:00.000Z", 0)], Now));
        Assert.Null(LastLoopTime.TrioRunningTemp([TempBasal("2026-12-03T09:55:00.000Z", null)], Now));
    }

    private static JsonObject IdleStatus(string reason = "minGuardBG 34<70 75m left and 0 ~ req 0U/hr: no temp required",
        double duration = 0, double? units = null, bool received = true, string device = "Trio")
    {
        var suggested = new JsonObject { ["timestamp"] = SuggestedAt, ["rate"] = 0.0, ["duration"] = duration, ["reason"] = reason };
        if (units is { } u) suggested["units"] = u;
        return new JsonObject
        {
            ["device"] = device,
            ["openaps"] = new JsonObject { ["suggested"] = suggested, ["enacted"] = Enacted(EnactedAt, received) },
        };
    }

    [Fact]
    public void DeterminationThatKeepsTheTemp_IsAnIdleCycle() =>
        Assert.Equal(S(SuggestedAt), LastLoopTime.TrioIdleCycle(IdleStatus(), Now));

    [Fact]
    public void DeterminationsThatAskForAChange_AreNoIdleCycle()
    {
        Assert.Null(LastLoopTime.TrioIdleCycle(IdleStatus(duration: 30), Now));
        Assert.Null(LastLoopTime.TrioIdleCycle(IdleStatus(units: 0.6), Now));
        Assert.Null(LastLoopTime.TrioIdleCycle(IdleStatus("Eventual BG 180 > 120; canceling temp"), Now));
        Assert.Null(LastLoopTime.TrioIdleCycle(IdleStatus("Eventual BG 110 in range, a temp basal is active, canceling current temp"), Now));
        Assert.Null(LastLoopTime.TrioIdleCycle(IdleStatus("Eventual BG 110 in range, no temp basal is active, doing nothing"), Now));
        Assert.Null(LastLoopTime.TrioIdleCycle(IdleStatus(""), Now));
    }

    [Theory]
    [InlineData("minGuardBG 34<70 75m left and 0 ~ req 0U/hr: no temp required")]
    [InlineData("Eventual BG 92 < 120, temp 0 ~< req 0U/hr. ")]
    [InlineData("Eventual BG 92 &lt; 120, temp 0 ~&lt; req 0U/hr. ")]
    [InlineData("Eventual BG 232 >= 135,  insulinReq 0.4 temp 1.2 >~ req 1.1U/hr. ")]
    [InlineData("Eventual BG 232 &gt;= 135, temp 1.2 &gt;~ req 1.1U/hr. ")]
    [InlineData("100 in range: no temp required, temp 1 ~ req 1U/hr. ")]
    public void EveryKeepTheTempWording_IsAnIdleCycle(string reason) =>
        Assert.Equal(S(SuggestedAt), LastLoopTime.TrioIdleCycle(IdleStatus(reason), Now));

    [Fact]
    public void IdleCycleDatedInTheFuture_DoesNotCount() =>
        Assert.Null(LastLoopTime.TrioIdleCycle(IdleStatus(), Swift.FromUnix(S(SuggestedAt) - 120)));

    [Fact]
    public void IdleCycleAfterAMissedEnact_DoesNotCount() =>
        Assert.Null(LastLoopTime.TrioIdleCycle(IdleStatus(received: false), Now));

    [Fact]
    public void OtherUploaders_HaveNoIdleCycle() =>
        Assert.Null(LastLoopTime.TrioIdleCycle(IdleStatus(device: "openaps://iPhone"), Now));

    [Fact]
    public void IdleCycle_CountsOnlyWhileTheTempIsPlannedToRun()
    {
        var temp = (S("2026-12-03T10:00:00.000Z"), S("2026-12-03T10:30:00.000Z"));
        var during = S("2026-12-03T10:20:00.000Z");
        var enacted = S("2026-12-03T10:00:04.000Z");
        double? Cycle(double? idle, (double, double)? span) => LastLoopTime.TrioCycleDuringTemp(idle, span, enacted, null);
        Assert.Equal(during, Cycle(during, temp));
        Assert.Null(Cycle(S("2026-12-03T10:30:00.000Z"), temp));
        Assert.Null(Cycle(S("2026-12-03T09:59:00.000Z"), temp));
        Assert.Null(Cycle(during, null));
        Assert.Null(Cycle(null, temp));
    }

    [Fact]
    public void DeterminationThatAsksForATempBasal_GivesItsTime()
    {
        static JsonObject Status(JsonObject suggested, string device = "Trio") =>
            new() { ["device"] = device, ["openaps"] = new JsonObject { ["suggested"] = suggested } };
        Assert.Equal(S(SuggestedAt), LastLoopTime.TrioTempRequest(Status(new JsonObject { ["deliverAt"] = SuggestedAt, ["timestamp"] = UploadedAt, ["duration"] = 30.0 })));
        Assert.Equal(S(SuggestedAt), LastLoopTime.TrioTempRequest(Status(new JsonObject { ["timestamp"] = SuggestedAt, ["duration"] = 30.0 })));
        Assert.Null(LastLoopTime.TrioTempRequest(Status(new JsonObject { ["deliverAt"] = SuggestedAt, ["duration"] = 0.0 })));
        Assert.Null(LastLoopTime.TrioTempRequest(Status(new JsonObject { ["deliverAt"] = SuggestedAt, ["duration"] = 30.0 }, "openaps://iPhone")));
    }

    [Fact]
    public void TrioEnactedTime_UnlessThePumpMissedTheEnact()
    {
        Assert.Equal(S(EnactedAt), LastLoopTime.TrioEnactedTime(IdleStatus()));
        Assert.Null(LastLoopTime.TrioEnactedTime(IdleStatus(received: false)));
        Assert.Null(LastLoopTime.TrioEnactedTime(TrioStatus()));
    }

    [Fact]
    public void TrioSetTheTemp_WhenItEnactedSinceItsStartOrTheTempFollowedARequest()
    {
        var start = S("2026-12-03T10:00:00.000Z");
        Assert.True(LastLoopTime.TrioSetTemp(start, start, null));
        Assert.False(LastLoopTime.TrioSetTemp(start, start - 1, null));
        Assert.True(LastLoopTime.TrioSetTemp(start, start - 600, start - 2));
        Assert.True(LastLoopTime.TrioSetTemp(start, null, start - 15));
        Assert.False(LastLoopTime.TrioSetTemp(start, null, start - 16));
        Assert.False(LastLoopTime.TrioSetTemp(start, null, start + 1));
        Assert.False(LastLoopTime.TrioSetTemp(start, null, null));
    }

    [Fact]
    public void IdleCyclesDuringATempSetByHand_DoNotCount()
    {
        var temp = (S("2026-12-03T10:00:00.000Z"), S("2026-12-03T11:00:00.000Z"));
        var during = S("2026-12-03T10:20:00.000Z");
        var enactedBefore = S("2026-12-03T09:55:03.000Z");
        Assert.Null(LastLoopTime.TrioCycleDuringTemp(during, temp, enactedBefore, null));
        Assert.Null(LastLoopTime.TrioCycleDuringTemp(during, temp, enactedBefore, enactedBefore));
    }

    [Fact]
    public void IdleCyclesCount_AfterATempThatFollowedARequestWhoseEnactNeverReachedNightscout()
    {
        var start = S("2026-12-03T10:00:00.000Z");
        var temp = (start, start + 3600);
        for (var minutes = 5.0; minutes <= 30; minutes += 5)
        {
            var idle = start + minutes * 60;
            Assert.Equal(idle, LastLoopTime.TrioCycleDuringTemp(idle, temp, start - 600, start - 1));
        }
    }

    // Through DeviceStatusState, as the hub applies each fetch.

    private static JsonArray One(JsonObject ds) => new(ds);

    [Fact]
    public void State_TrioThatCannotReachThePump_KeepsTheEnactedTime()
    {
        var state = new DeviceStatusState();
        state.Apply(One(TrioStatus(Enacted(EnactedAt), clock: "2026-12-03T10:35:05.000Z")), Now, null, TimeZoneInfo.Utc);
        Assert.Equal(S(EnactedAt), state.LastLoopTime);
    }

    [Fact]
    public void State_TrioTempBasalTreatment_MovesTheLoopTimeUp()
    {
        var state = new DeviceStatusState();
        state.Apply(One(TrioStatus(Enacted(EnactedAt))), Now, null, TimeZoneInfo.Utc);
        state.ApplyTrioTreatments([Treatment("Temp Basal", "2026-12-03T10:25:00.000Z")], Now);
        Assert.Equal(S("2026-12-03T10:25:00.000Z"), state.LastLoopTime);
    }

    [Fact]
    public void State_IdleCyclesDuringATempTrioSet_CountAsLoopCycles()
    {
        var state = new DeviceStatusState();
        var idle = IdleStatus();
        idle["openaps"]!["enacted"]!["timestamp"] = "2026-12-03T09:55:04.000Z";
        state.Apply(One(idle), Now, null, TimeZoneInfo.Utc);
        state.ApplyTrioTreatments([TempBasal("2026-12-03T09:55:03.000Z", 90)], Now);
        Assert.Equal(S(SuggestedAt), state.LastLoopTime);
    }

    [Fact]
    public void State_TreatmentsOfOtherUploaders_LeaveTheLoopTime()
    {
        var state = new DeviceStatusState();
        state.Apply(One(new JsonObject
        {
            ["device"] = "loop://iPhone",
            ["loop"] = new JsonObject { ["timestamp"] = "2026-12-03T10:29:00Z" },
            ["pump"] = new JsonObject { ["clock"] = "2026-12-03T10:30:00Z" },
        }), Now, null, TimeZoneInfo.Utc);
        state.ApplyTrioTreatments([Treatment("Temp Basal", "2026-12-03T10:35:00.000Z")], Now);
        Assert.Equal(S("2026-12-03T10:30:00Z"), state.LastLoopTime);
    }

    [Fact]
    public void State_DeviceChange_ForgetsTrioEvidence()
    {
        var state = new DeviceStatusState();
        var idle = IdleStatus();
        idle["openaps"]!["enacted"]!["timestamp"] = "2026-12-03T09:55:04.000Z";
        state.Apply(One(idle), Now, null, TimeZoneInfo.Utc);
        state.ApplyTrioTreatments([TempBasal("2026-12-03T09:55:03.000Z", 90)], Now);
        Assert.NotNull(state.TrioRunningTemp);
        state.Apply(One(new JsonObject
        {
            ["device"] = "loop://iPhone",
            ["loop"] = new JsonObject { ["timestamp"] = "2026-12-03T10:29:00Z" },
        }), Now, null, TimeZoneInfo.Utc);
        Assert.Null(state.TrioRunningTemp);
        Assert.Null(state.TrioTempRequest);
    }
}
