using LFHub.Apns;
using LFHub.Engine.Alarms;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// The engine under Focus: the mode a phone reported decides what is delivered, held, quieted or stopped.
public class AlarmModeDeliveryTests
{
    private static AlarmConfiguration Focus() => new()
    {
        ModeSource = AlarmModeSource.Focus,
        Modes = [new("default", "Default"), new("night", "Night")],
    };

    private static Alarm Low(AlarmModeLevel @default, AlarmModeLevel night)
    {
        var a = Alarm.Create(AlarmType.Low);
        a.ModeLevels = new Dictionary<string, AlarmModeLevel> { ["default"] = @default, ["night"] = night };
        return a;
    }

    /// A device in <paramref name="mode"/> with one Low alarm, and a low reading checked once.
    private static async Task<(EngineHarness H, FakeStore.Row Device, Alarm Alarm)> LowInAsync(string? mode,
        AlarmModeLevel @default, AlarmModeLevel night, AlarmConfiguration? config = null)
    {
        var h = new EngineHarness();
        var low = Low(@default, night);
        var device = h.AlarmDevice([low], config ?? Focus(), r => r.ModeId = mode);
        h.Readings(90, 70);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        return (h, device, low);
    }

    [Fact]
    public async Task AlarmHeldInOneMode_IsDeliveredAfterTheReport()
    {
        var (h, device, low) = await LowInAsync("night", AlarmModeLevel.Repeat, AlarmModeLevel.Off);
        Assert.Empty(h.Apns.Alarms);
        Assert.Null(device.ActiveAlarm);

        h.Advance(TimeSpan.FromSeconds(20));
        Assert.True(h.Store.ReportMode(device.Id, null, h.Now));
        await h.FromAppAsync();
        var push = Assert.Single(h.Apns.Alarms);
        Assert.Equal(low.Id, push.AlarmId);
        Assert.True(push.Ring);
        Assert.True(device.ActiveAlarm!.Repeat);
    }

    [Fact]
    public async Task SilentLevel_DeliversWithoutRinging()
    {
        var (h, device, _) = await LowInAsync("night", AlarmModeLevel.Repeat, AlarmModeLevel.Silent);
        var push = Assert.Single(h.Apns.Alarms);
        Assert.False(push.Ring);
        Assert.Equal("default", push.Sound);
        Assert.False(device.ActiveAlarm!.Repeat);
    }

    [Fact]
    public async Task OnceLevel_RingsOnce()
    {
        var (h, _, _) = await LowInAsync(null, AlarmModeLevel.Once, AlarmModeLevel.Off);
        var push = Assert.Single(h.Apns.Alarms);
        Assert.True(push.Ring);
        Assert.True(push.RingOnce);
    }

    [Fact]
    public async Task UnknownMode_IsDefault()
    {
        var (h, _, _) = await LowInAsync("deleted", AlarmModeLevel.Repeat, AlarmModeLevel.Off);
        Assert.True(Assert.Single(h.Apns.Alarms).Ring);
    }

    [Fact]
    public async Task ClockExport_IgnoresTheReportedMode()
    {
        var (h, _, _) = await LowInAsync("night", AlarmModeLevel.Off, AlarmModeLevel.Off, new AlarmConfiguration());
        Assert.True(Assert.Single(h.Apns.Alarms).Ring);
    }

    [Fact]
    public async Task RingingAlarm_IsStoppedByAModeItIsOffIn()
    {
        var (h, device, low) = await LowInAsync(null, AlarmModeLevel.Repeat, AlarmModeLevel.Off);
        Assert.True(device.ActiveAlarm!.Ring);

        h.Advance(TimeSpan.FromSeconds(61));
        h.Store.ReportMode(device.Id, "night", h.Now);
        await h.FromAppAsync();
        var stop = Assert.Single(h.Apns.Stops);
        Assert.Equal((low.Id, AlarmStopReason.Cleared), (stop.AlarmId, stop.Reason));
        Assert.Null(device.ActiveAlarm);
        Assert.Null(device.AlarmState!.CurrentAlarmId);

        await h.TicksAsync(TimeSpan.FromMinutes(3));
        Assert.Single(h.Apns.Alarms);
        Assert.Null(device.ActiveAlarm);
    }

    [Fact]
    public async Task RingingAlarm_IsQuietedBySilent_AndSoundsAgainWithSound()
    {
        var (h, device, low) = await LowInAsync(null, AlarmModeLevel.Repeat, AlarmModeLevel.Silent);

        h.Advance(TimeSpan.FromSeconds(20));
        h.Store.ReportMode(device.Id, "night", h.Now);
        await h.FromAppAsync();
        var stop = Assert.Single(h.Apns.Stops);
        Assert.Equal((low.Id, AlarmStopReason.RingDone), (stop.AlarmId, stop.Reason));
        Assert.Null(device.ActiveAlarm);
        Assert.Equal(low.Id, device.AlarmState!.CurrentAlarmId);

        // Quiet: no repeats while it stays silent.
        await h.TicksAsync(TimeSpan.FromMinutes(2));
        Assert.Single(h.Apns.Alarms);

        h.Store.ReportMode(device.Id, null, h.Now);
        await h.FromAppAsync();
        Assert.Equal(2, h.Apns.Alarms.Count);
        Assert.True(h.Apns.Alarms[1].Ring);
        Assert.True(device.ActiveAlarm!.Repeat);
    }

    [Fact]
    public async Task ModeReportedDuringACheck_DiscardsTheCheck()
    {
        var h = new EngineHarness();
        var low = Low(AlarmModeLevel.Repeat, AlarmModeLevel.Off);
        var device = h.AlarmDevice([low], Focus());
        h.Readings(90, 70);
        await h.ReconcileAsync();
        h.Store.BeforeSave = () =>
        {
            h.Store.BeforeSave = null;
            h.Store.ReportMode(device.Id, "night", h.Now);
        };
        await h.NewDataAsync();
        Assert.Empty(h.Apns.Alarms);
        Assert.Null(device.ActiveAlarm);

        // The check the report starts runs in the new mode.
        await h.FromAppAsync();
        Assert.Empty(h.Apns.Alarms);
    }
}
