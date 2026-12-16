using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine.Alarms;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// <summary>
/// Joint alarms: a joint snooze silences the joint alarms of its type on every phone of the
/// patient, and leaves every other alarm alone.
/// </summary>
public class JointSnoozeTests
{
    private static Alarm Alarm(AlarmType type, bool joint, Action<Alarm>? edit = null)
    {
        var alarm = LFHub.Engine.Alarms.Alarm.Create(type);
        alarm.Joint = joint;
        edit?.Invoke(alarm);
        return alarm;
    }

    private static Task SnoozeAsync(EngineHarness h, AlarmType type, TimeSpan for_, Guid? by = null) =>
        h.Store.SetJointSnoozeAsync(h.Patient.Id,
            new JointSnooze(type.RawValue(), h.Now + for_, by, "Phone A", h.Now));

    [Fact]
    public async Task JointSnooze_SilencesTheJointAlarmsOfItsTypeOnEveryPhoneUntilItEnds()
    {
        var h = new EngineHarness();
        var a = Alarm(AlarmType.Low, joint: true);
        var b = Alarm(AlarmType.Low, joint: true);
        var own = Alarm(AlarmType.Low, joint: false);
        h.AlarmDevice([a]);
        h.AlarmDevice([b]);
        h.AlarmDevice([own]);
        await SnoozeAsync(h, AlarmType.Low, TimeSpan.FromMinutes(30));

        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.Equal([own.Id], h.Apns.Alarms.Select(p => p.AlarmId));

        // Each phone's joint alarm fires again on the first reading after the snooze.
        h.Apns.Alarms.Clear();
        for (var i = 0; i < 6; i++)
        {
            h.NextReading(70);
            await h.NewDataAsync();
        }
        Assert.Equal(new[] { a.Id, b.Id }.Order(), h.Apns.Alarms.Select(p => p.AlarmId).Where(id => id != own.Id).Distinct().Order());
    }

    [Fact]
    public async Task JointSnooze_LeavesJointAlarmsOfOtherTypesAlone()
    {
        var h = new EngineHarness();
        var low = Alarm(AlarmType.Low, joint: true);
        h.AlarmDevice([low]);
        await SnoozeAsync(h, AlarmType.High, TimeSpan.FromMinutes(30));

        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.Equal([low.Id], h.Apns.Alarms.Select(p => p.AlarmId));
    }

    [Fact]
    public async Task JointSnooze_StopsAJointAlarmThatSounds()
    {
        var h = new EngineHarness();
        var low = Alarm(AlarmType.Low, joint: true);
        var device = h.AlarmDevice([low]);
        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.Equal(low.Id, device.ActiveAlarm?.AlarmId);

        await SnoozeAsync(h, AlarmType.Low, TimeSpan.FromMinutes(30));
        await h.FromAppAsync();
        Assert.Null(device.ActiveAlarm);
        Assert.Equal([(low.Id, AlarmStopReason.Silenced)], h.Apns.Stops.Select(s => (s.AlarmId, s.Reason)));
    }

    [Fact]
    public async Task OwnSnooze_ThatEndsLaterHolds()
    {
        var h = new EngineHarness();
        var low = Alarm(AlarmType.Low, joint: true, a => a.SnoozedUntil = EngineHarness.Start.AddMinutes(60));
        h.AlarmDevice([low]);
        await SnoozeAsync(h, AlarmType.Low, TimeSpan.FromMinutes(10));

        h.Readings(90, 70);
        await h.ReconcileAsync();
        for (var i = 0; i < 4; i++)
        {
            h.NextReading(70);
            await h.NewDataAsync();
        }
        Assert.Empty(h.Apns.Alarms);
    }

    /// Three phones whose Low alarm fired on the same reading: A's and B's joint, C's its own.
    private static async Task<(EngineHarness H, FakeStore.Row A, FakeStore.Row B, FakeStore.Row C)> SoundingAsync()
    {
        var h = new EngineHarness();
        var a = h.AlarmDevice([Alarm(AlarmType.Low, joint: true)], edit: r => r.Name = "Phone A");
        var b = h.AlarmDevice([Alarm(AlarmType.Low, joint: true)], edit: r =>
        {
            r.Name = "Phone B";
            r.ClientSettings = new System.Text.Json.Nodes.JsonObject
            {
                ["timeZone"] = "Europe/Stockholm",
                ["timeFormat"] = "h:mm a",
            };
        });
        var c = h.AlarmDevice([Alarm(AlarmType.Low, joint: false)], edit: r => r.Name = "Phone C");
        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.All(new[] { a, b, c }, d => Assert.NotNull(d.ActiveAlarm));
        return (h, a, b, c);
    }

    [Fact]
    public async Task SnoozeForEveryone_StopsItOnTheOtherJointPhonesAndSaysWho()
    {
        var (h, a, b, c) = await SoundingAsync();
        var bAlarm = b.ActiveAlarm!;
        var cAlarm = c.ActiveAlarm!;

        await h.Engine.JointSnoozeAsync(a.ToDevice(), AlarmType.Low, h.Now.AddMinutes(30));
        Assert.Equal(new JointSnooze(AlarmType.Low.RawValue(), h.Now.AddMinutes(30), a.Id, "Phone A", h.Now),
            Assert.Single(h.Store.JointSnoozes.Values));
        Assert.Null(a.ActiveAlarm);
        Assert.Null(b.ActiveAlarm);
        Assert.Equal(cAlarm, c.ActiveAlarm);

        // A stops its own system alarm; B gets a stop push in its own time zone and format.
        var stop = Assert.Single(h.Apns.Stops);
        Assert.Equal((bAlarm.AlarmId, AlarmStopReason.Silenced, bAlarm.Title, "Snoozed by Phone A until 2:30 PM"),
            (stop.AlarmId, stop.Reason, stop.Title, stop.Subtitle));

        // The next minutes repeat C's alarm only.
        h.Apns.Alarms.Clear();
        await h.TicksAsync(TimeSpan.FromMinutes(5));
        Assert.All(h.Apns.Alarms, p => Assert.Equal(cAlarm.AlarmId, p.AlarmId));
        Assert.NotEmpty(h.Apns.Alarms);
    }

    [Fact]
    public async Task AcknowledgeForEveryone_StopsItWithoutASnooze()
    {
        var (h, a, b, _) = await SoundingAsync();
        await h.Engine.JointSnoozeAsync(a.ToDevice(), AlarmType.Low, null);
        Assert.Empty(h.Store.JointSnoozes);
        Assert.Null(b.ActiveAlarm);
        Assert.Equal("Acknowledged by Phone A", Assert.Single(h.Apns.Stops).Subtitle);
    }

    [Fact]
    public async Task SnoozeForEveryone_LeavesJointAlarmsOfAnotherTypeSounding()
    {
        var h = new EngineHarness();
        var a = h.AlarmDevice([Alarm(AlarmType.Low, joint: true)]);
        var b = h.AlarmDevice([Alarm(AlarmType.Low, joint: true)]);
        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();

        await h.Engine.JointSnoozeAsync(a.ToDevice(), AlarmType.High, h.Now.AddMinutes(30));
        Assert.NotNull(a.ActiveAlarm);
        Assert.NotNull(b.ActiveAlarm);
        Assert.Empty(h.Apns.Stops);
    }

    [Fact]
    public async Task StopThatApnsRefused_IsSentAgainWithTheSameText()
    {
        var (h, a, b, _) = await SoundingAsync();
        var bAlarm = b.ActiveAlarm!.AlarmId;
        h.Apns.Result = new PushResult(false, "503", false, 503);
        await h.Engine.JointSnoozeAsync(a.ToDevice(), AlarmType.Low, h.Now.AddMinutes(30));
        h.Apns.Result = new PushResult(true, "200", false, 200);
        h.Apns.Stops.Clear();
        await h.TicksAsync(TimeSpan.FromMinutes(1));
        Assert.Equal([(bAlarm, "Snoozed by Phone A until 2:30 PM")],
            h.Apns.Stops.Where(s => s.AlarmId == bAlarm).Select(s => (s.AlarmId, s.Subtitle)));
    }

    [Fact]
    public async Task CheckThatReadTheDeviceBeforeAJointSnooze_DoesNotSave()
    {
        var h = new EngineHarness();
        var low = Alarm(AlarmType.Low, joint: true);
        var device = h.AlarmDevice([low]);
        h.Readings(90, 70);
        await h.ReconcileAsync();
        h.Store.BeforeSave = () =>
        {
            h.Store.BeforeSave = null;
            SnoozeAsync(h, AlarmType.Low, TimeSpan.FromMinutes(30)).GetAwaiter().GetResult();
        };
        await h.NewDataAsync();
        Assert.Empty(h.Apns.Alarms);
        Assert.Null(device.ActiveAlarm);
    }
}
