using LFHub.Engine;
using LFHub.Engine.Alarms;
using static LFHub.Tests.Alarms.AlarmTestKit;

namespace LFHub.Tests.Alarms;

/// The evaluator under Focus: each alarm's level in the mode in effect, and Clock untouched.
public class AlarmModeRuleTests
{
    private static AlarmConfiguration Focus() => new()
    {
        ModeSource = AlarmModeSource.Focus,
        Modes = [new("default", "Default"), new("night", "Night")],
    };

    private static Dictionary<string, AlarmModeLevel> Levels(AlarmModeLevel @default, AlarmModeLevel night) =>
        new() { ["default"] = @default, ["night"] = night };

    private static Alarm Low(Dictionary<string, AlarmModeLevel>? levels) => A(AlarmType.Low, a => a.ModeLevels = levels);

    /// Three in the morning UTC: night under the default day/night window.
    private static readonly DateTime Night = new(2026, 7, 1, 3, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(AlarmModeLevel.Silent, false, false)]
    [InlineData(AlarmModeLevel.Once, true, false)]
    [InlineData(AlarmModeLevel.Repeat, true, true)]
    public void Level_DecidesSoundAndRepeat(AlarmModeLevel level, bool sound, bool repeat)
    {
        var low = Low(Levels(AlarmModeLevel.Off, level));
        var e = Eval([low], Data(T0, [90, 70]), T0, cfg: Focus(), modeId: "night");
        Assert.True(Fires(e, low));
        Assert.Equal(sound, e.Fire!.PlaySound);
        Assert.Equal(repeat, e.Fire.RepeatSound);
        Assert.Equal(level, e.State.CurrentAlarmLevel);
    }

    [Fact]
    public void Level_DecidesSoundWhatever_TheClockOptionsSay()
    {
        var low = A(AlarmType.Low, a =>
        {
            a.PlaySoundOption = PlaySoundOption.Never;
            a.RepeatSoundOption = RepeatSoundOption.Never;
            a.ActiveOption = ActiveOption.Night;
            a.ModeLevels = Levels(AlarmModeLevel.Repeat, AlarmModeLevel.Off);
        });
        var e = Eval([low], Data(T0, [90, 70]), T0, cfg: Focus(), modeId: "default");
        Assert.True(e.Fire!.PlaySound);
        Assert.True(e.Fire.RepeatSound);
    }

    [Fact]
    public void Off_DoesNotFireAndWaitsUnsnoozed_ThenFiresAfterAModeChange()
    {
        var low = Low(Levels(AlarmModeLevel.Repeat, AlarmModeLevel.Off));
        var data = Data(T0, [90, 70]);
        var held = Eval([low], data, T0, cfg: Focus(), modeId: "night");
        Assert.Null(held.Fire);
        Assert.Null(held.State.LastBGAlarmTime);
        Assert.Null(held.State.CurrentAlarmId);
        Assert.Null(low.SnoozedUntil);

        // The same reading, a minute later, in Default.
        var now = T0.AddMinutes(1);
        var e = Eval([low], data, now, held.State.Checked(now), Focus(), modeId: "default");
        Assert.True(Fires(e, low));
        Assert.True(e.Fire!.RepeatSound);
    }

    [Fact]
    public void Off_LeavesConditionMarkersUntouched()
    {
        var start = A(AlarmType.OverrideStart, a => a.ModeLevels = Levels(AlarmModeLevel.Once, AlarmModeLevel.Off));
        var data = Data(T0, with: d => d with { LatestOverrideStart = T0.AddMinutes(-5) });
        var held = Eval([start], data, T0, cfg: Focus(), modeId: "night");
        Assert.Null(held.Fire);
        Assert.Null(held.State.LastOverrideStartNotified);

        var e = Eval([start], data, T0.AddMinutes(1), held.State, Focus(), modeId: "default");
        Assert.True(Fires(e, start));
        Assert.Equal(T0.AddMinutes(-5), e.State.LastOverrideStartNotified);
    }

    [Fact]
    public void MissingEntry_TakesTheDefaultLevel()
    {
        var low = Low(new Dictionary<string, AlarmModeLevel> { ["default"] = AlarmModeLevel.Silent });
        var e = Eval([low], Data(T0, [90, 70]), T0, cfg: Focus(), modeId: "night");
        Assert.True(Fires(e, low));
        Assert.False(e.Fire!.PlaySound);
        Assert.Equal(AlarmModeLevel.Silent, e.State.CurrentAlarmLevel);

        var off = Low(new Dictionary<string, AlarmModeLevel> { ["default"] = AlarmModeLevel.Off });
        Assert.Null(Eval([off], Data(T0, [90, 70]), T0, cfg: Focus(), modeId: "night").Fire);
    }

    [Fact]
    public void MissingEntryAndDefault_IsRepeat()
    {
        var low = Low(new Dictionary<string, AlarmModeLevel> { ["night"] = AlarmModeLevel.Off });
        var e = Eval([low], Data(T0, [90, 70]), T0, cfg: Focus(), modeId: "weekend");
        Assert.True(Fires(e, low));
        Assert.True(e.Fire!.PlaySound);
        Assert.True(e.Fire.RepeatSound);
    }

    [Fact]
    public void NoMode_IsDefault()
    {
        var low = Low(Levels(AlarmModeLevel.Silent, AlarmModeLevel.Off));
        var e = Eval([low], Data(T0, [90, 70]), T0, cfg: Focus());
        Assert.True(Fires(e, low));
        Assert.False(e.Fire!.PlaySound);
    }

    [Theory]
    // active, play, repeat → day level, night level (LoopFollow's Alarm.clockLevel(night:)).
    [InlineData(ActiveOption.Always, PlaySoundOption.Always, RepeatSoundOption.Always, AlarmModeLevel.Repeat, AlarmModeLevel.Repeat)]
    [InlineData(ActiveOption.Day, PlaySoundOption.Always, RepeatSoundOption.Always, AlarmModeLevel.Repeat, AlarmModeLevel.Off)]
    [InlineData(ActiveOption.Night, PlaySoundOption.Always, RepeatSoundOption.Never, AlarmModeLevel.Off, AlarmModeLevel.Once)]
    [InlineData(ActiveOption.Always, PlaySoundOption.Day, RepeatSoundOption.Always, AlarmModeLevel.Repeat, AlarmModeLevel.Silent)]
    [InlineData(ActiveOption.Always, PlaySoundOption.Night, RepeatSoundOption.Day, AlarmModeLevel.Silent, AlarmModeLevel.Once)]
    [InlineData(ActiveOption.Always, PlaySoundOption.Never, RepeatSoundOption.Always, AlarmModeLevel.Silent, AlarmModeLevel.Silent)]
    [InlineData(ActiveOption.Always, PlaySoundOption.Always, RepeatSoundOption.Night, AlarmModeLevel.Once, AlarmModeLevel.Repeat)]
    public void ClockLevel_FollowsTheClockOptions(ActiveOption active, PlaySoundOption play, RepeatSoundOption repeat,
        AlarmModeLevel day, AlarmModeLevel night)
    {
        var low = A(AlarmType.Low, a =>
        {
            a.ActiveOption = active;
            a.PlaySoundOption = play;
            a.RepeatSoundOption = repeat;
        });
        Assert.Equal(day, AlarmModes.ClockLevel(low, night: false));
        Assert.Equal(night, AlarmModes.ClockLevel(low, night: true));
        Assert.Equal(new Dictionary<string, AlarmModeLevel> { ["default"] = day, ["night"] = night },
            AlarmModes.ClockModeLevels(low, hasNight: true));
        Assert.Equal(new Dictionary<string, AlarmModeLevel> { ["default"] = day },
            AlarmModes.ClockModeLevels(low, hasNight: false));
    }

    [Fact]
    public void AlarmWithoutLevels_HasTheLevelsItsClockOptionsGive()
    {
        // Day only, with sound by day: repeat in Default, off in Night, Default's level in any other mode.
        var low = A(AlarmType.Low, a =>
        {
            a.ActiveOption = ActiveOption.Day;
            a.PlaySoundOption = PlaySoundOption.Day;
        });
        Assert.Null(Eval([low], Data(T0, [90, 70]), T0, cfg: Focus(), modeId: "night").Fire);
        var e = Eval([low], Data(Night, [90, 70]), Night, cfg: Focus(), modeId: "default");
        Assert.True(Fires(e, low));
        Assert.True(e.Fire!.PlaySound);
        Assert.True(e.Fire.RepeatSound);
        Assert.Equal(AlarmModeLevel.Repeat, e.State.CurrentAlarmLevel);
        Assert.True(Fires(Eval([low], Data(T0, [90, 70]), T0, cfg: Focus(), modeId: "weekend"), low));

        // Without a Night mode the night level is not used: Night is then an unknown mode, Default.
        var noNight = new AlarmConfiguration { ModeSource = AlarmModeSource.Focus, Modes = [new("default", "Default")] };
        Assert.True(Fires(Eval([low], Data(T0, [90, 70]), T0, cfg: noNight, modeId: "night"), low));
    }

    [Theory]
    [InlineData(AlarmModeLevel.Silent, false, false)]
    [InlineData(AlarmModeLevel.Once, true, false)]
    [InlineData(AlarmModeLevel.Repeat, true, true)]
    public void Temporary_FiresInEveryModeWithItsDefaultLevel(AlarmModeLevel level, bool sound, bool repeat)
    {
        var temp = A(AlarmType.Temporary, a => a.ModeLevels = Levels(level, AlarmModeLevel.Off));
        var e = Eval([temp], Data(T0, [90, 60]), T0, cfg: Focus(), modeId: "night");
        Assert.True(Fires(e, temp));
        Assert.Equal(sound, e.Fire!.PlaySound);
        Assert.Equal(repeat, e.Fire.RepeatSound);
        Assert.Contains(temp.Id, e.DisableAlarms);
    }

    [Fact]
    public void Temporary_OffOrNoDefaultLevel_IsRepeat()
    {
        foreach (var levels in new[] { Levels(AlarmModeLevel.Off, AlarmModeLevel.Off), new Dictionary<string, AlarmModeLevel>() })
        {
            var temp = A(AlarmType.Temporary, a => a.ModeLevels = levels);
            var e = Eval([temp], Data(T0, [90, 60]), T0, cfg: Focus(), modeId: "night");
            Assert.True(Fires(e, temp));
            Assert.True(e.Fire!.PlaySound);
            Assert.True(e.Fire.RepeatSound);
        }
    }

    [Fact]
    public void Temporary_WithoutLevels_TakesTheLouderClockLevel()
    {
        var loud = A(AlarmType.Temporary, a => a.RepeatSoundOption = RepeatSoundOption.Night);
        var e1 = Eval([loud], Data(T0, [90, 60]), T0, cfg: Focus(), modeId: "default");
        Assert.True(e1.Fire!.RepeatSound);

        var temp = A(AlarmType.Temporary, a =>
        {
            a.ActiveOption = ActiveOption.Day;
            a.PlaySoundOption = PlaySoundOption.Never;
        });
        var e = Eval([temp], Data(Night, [90, 60]), Night, cfg: Focus(), modeId: "night");
        Assert.True(Fires(e, temp));
        Assert.False(e.Fire!.PlaySound);
    }

    [Fact]
    public void SnoozedAlarmOffInTheMode_DoesNotHoldBackLowerAlarms()
    {
        var urgent = A(AlarmType.Low, a =>
        {
            a.BelowBG = 55;
            a.SnoozedUntil = T0.AddMinutes(30);
            a.ModeLevels = Levels(AlarmModeLevel.Repeat, AlarmModeLevel.Off);
        });
        var low = Low(Levels(AlarmModeLevel.Repeat, AlarmModeLevel.Repeat));
        var data = Data(T0, [60, 50]);

        Assert.True(Fires(Eval([urgent, low], data, T0, cfg: Focus(), modeId: "night"), low));
        // Active in the mode, it holds them back as under Clock.
        Assert.Null(Eval([urgent, low], data, T0, cfg: Focus(), modeId: "default").Fire);
        Assert.Null(Eval([urgent, low], data, T0, modeId: "night").Fire);
    }

    [Fact]
    public void CurrentBgAlarm_FollowsTheLevelWhileReadingsAreStale()
    {
        var low = Low(Levels(AlarmModeLevel.Repeat, AlarmModeLevel.Silent));
        var data = Data(T0, [90, 70]);
        var first = Eval([low], data, T0, cfg: Focus(), modeId: "default");
        Assert.True(first.Fire!.PlaySound);

        // A later reading that is stale by now: BG alarms are not checked, the level still applies.
        data = Data(T0.AddMinutes(1), [70, 70]);
        var now = T0.AddMinutes(10);
        var quiet = Eval([low], data, now, first.State.Checked(now), Focus(), modeId: "night");
        Assert.Equal(low.Id, quiet.QuietedAlarmId);
        Assert.Equal(low.Id, quiet.State.CurrentAlarmId);

        now = now.AddMinutes(1);
        var loud = Eval([low], data, now, quiet.State.Checked(now), Focus(), modeId: "default");
        Assert.True(Fires(loud, low));
        Assert.True(loud.Fire!.PlaySound);

        var offInNight = Low(Levels(AlarmModeLevel.Repeat, AlarmModeLevel.Off));
        offInNight.Id = low.Id;
        now = now.AddMinutes(1);
        var off = Eval([offInNight], data, now, loud.State.Checked(now), Focus(), modeId: "night");
        Assert.Equal(low.Id, off.StoppedAlarmId);
        Assert.Null(off.State.CurrentAlarmId);
        Assert.Null(off.State.CurrentAlarmLevel);
    }

    [Fact]
    public void Mute_SilencesTheLevelAndRecordsIt()
    {
        var cfg = Focus();
        cfg.MuteUntil = T0.AddMinutes(30);
        var low = Low(Levels(AlarmModeLevel.Repeat, AlarmModeLevel.Repeat));
        var e = Eval([low], Data(T0, [90, 70]), T0, cfg: cfg, modeId: "default");
        Assert.False(e.Fire!.PlaySound);
        Assert.Equal(AlarmModeLevel.Repeat, e.State.CurrentAlarmLevel);

        // Mute ends: the level is unchanged, so nothing sounds anew.
        var later = T0.AddMinutes(31);
        var after = Eval([low], Data(later, [70, 70]), later, e.State.Checked(later), Focus(), modeId: "default");
        Assert.Null(after.Fire);
        Assert.Null(after.QuietedAlarmId);
    }

    [Fact]
    public void ModeLevels_AreNotReadUnderClock()
    {
        var low = Low(Levels(AlarmModeLevel.Off, AlarmModeLevel.Off));
        var clock = new AlarmConfiguration { ModeSource = AlarmModeSource.Clock, Modes = Focus().Modes };
        foreach (var cfg in new[] { new AlarmConfiguration(), clock })
        {
            var e = Eval([low], Data(T0, [90, 70]), T0, cfg: cfg, modeId: "night");
            Assert.True(Fires(e, low));
            Assert.True(e.Fire!.PlaySound);
            Assert.Null(e.State.CurrentAlarmLevel);
        }
    }

    [Fact]
    public void Clock_NightOnlyAlarmStaysSilentByDayWithLevelsPresent()
    {
        var low = A(AlarmType.Low, a =>
        {
            a.ActiveOption = ActiveOption.Night;
            a.ModeLevels = Levels(AlarmModeLevel.Repeat, AlarmModeLevel.Repeat);
        });
        Assert.Null(Eval([low], Data(T0, [90, 70]), T0, modeId: "default").Fire);
        Assert.True(Fires(Eval([low], Data(Night, [90, 70]), Night, modeId: "default"), low));
    }

    // Sound across a mode change, for the current alarm.

    /// A battery alarm (not BG-based, so it is checked every minute) fired in `from`.
    private static (Alarm Alarm, AlarmEvaluation First, AlarmData Data) Battery(AlarmModeLevel defaultLevel,
        AlarmModeLevel nightLevel, string from)
    {
        var battery = A(AlarmType.Battery, a => a.ModeLevels = Levels(defaultLevel, nightLevel));
        var data = Data(T0, with: d => d with { LatestBattery = 10 });
        var first = Eval([battery], data, T0, cfg: Focus(), modeId: from);
        Assert.True(Fires(first, battery));
        return (battery, first, data);
    }

    [Fact]
    public void SilentToSound_TriggersAgain()
    {
        var (battery, first, data) = Battery(AlarmModeLevel.Repeat, AlarmModeLevel.Silent, "night");
        Assert.False(first.Fire!.PlaySound);
        var now = T0.AddMinutes(1);
        var e = Eval([battery], data, now, first.State.Checked(now), Focus(), modeId: "default");
        Assert.True(Fires(e, battery));
        Assert.False(e.Fire!.IsPhaseChange);
        Assert.True(e.Fire.PlaySound);
        Assert.True(e.Fire.RepeatSound);

        // Once triggered with sound, it is not triggered again.
        var next = Eval([battery], data, now.AddMinutes(1), e.State.Checked(now.AddMinutes(1)), Focus(), modeId: "default");
        Assert.Null(next.Fire);
    }

    [Fact]
    public void SoundToSilent_QuietsAndStaysCurrent()
    {
        var (battery, first, data) = Battery(AlarmModeLevel.Repeat, AlarmModeLevel.Silent, "default");
        var now = T0.AddMinutes(1);
        var e = Eval([battery], data, now, first.State.Checked(now), Focus(), modeId: "night");
        Assert.Null(e.Fire);
        Assert.Equal(battery.Id, e.QuietedAlarmId);
        Assert.Null(e.StoppedAlarmId);
        Assert.Equal(battery.Id, e.State.CurrentAlarmId);
        Assert.Equal(AlarmModeLevel.Silent, e.State.CurrentAlarmLevel);
    }

    [Fact]
    public void Off_StopsTheCurrentAlarm()
    {
        var (battery, first, data) = Battery(AlarmModeLevel.Repeat, AlarmModeLevel.Off, "default");
        var now = T0.AddMinutes(1);
        var e = Eval([battery], data, now, first.State.Checked(now), Focus(), modeId: "night");
        Assert.Null(e.Fire);
        Assert.Equal(battery.Id, e.StoppedAlarmId);
        Assert.Null(e.State.CurrentAlarmId);
        Assert.Null(e.State.CurrentAlarmLevel);
    }

    [Fact]
    public void OnceToRepeat_AppliesFromTheNextFiring()
    {
        var (battery, first, data) = Battery(AlarmModeLevel.Once, AlarmModeLevel.Repeat, "default");
        var now = T0.AddMinutes(1);
        var e = Eval([battery], data, now, first.State.Checked(now), Focus(), modeId: "night");
        Assert.Null(e.Fire);
        Assert.Null(e.QuietedAlarmId);
    }

    [Fact]
    public void CurrentBgAlarm_FollowsTheLevelBeforeTheNextReading()
    {
        var low = Low(Levels(AlarmModeLevel.Repeat, AlarmModeLevel.Silent));
        var data = Data(T0, [90, 70]);
        var first = Eval([low], data, T0, cfg: Focus(), modeId: "default");
        Assert.True(first.Fire!.PlaySound);

        // Same reading: the once-per-reading rule holds the condition back, the level applies.
        var now = T0.AddMinutes(1);
        var quiet = Eval([low], data, now, first.State.Checked(now), Focus(), modeId: "night");
        Assert.Equal(low.Id, quiet.QuietedAlarmId);
        Assert.Null(quiet.Fire);

        now = now.AddMinutes(1);
        var loud = Eval([low], data, now, quiet.State.Checked(now), Focus(), modeId: "default");
        Assert.True(Fires(loud, low));
        Assert.True(loud.Fire!.PlaySound);

        var offLevels = Low(Levels(AlarmModeLevel.Repeat, AlarmModeLevel.Off));
        offLevels.Id = low.Id;
        now = now.AddMinutes(1);
        var off = Eval([offLevels], data, now, loud.State.Checked(now), Focus(), modeId: "night");
        Assert.Equal(low.Id, off.StoppedAlarmId);
        Assert.Null(off.State.CurrentAlarmId);
    }
}
