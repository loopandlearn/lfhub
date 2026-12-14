namespace LFHub.Engine.Alarms;

/// <summary>How much of an alarm applies in an alarm mode (LoopFollow's AlarmModeLevel).</summary>
public enum AlarmModeLevel
{
    /// The alarm does not apply: it does not fire and waits, unsnoozed, for a mode it applies in.
    Off,
    /// It fires without sound.
    Silent,
    /// It fires with sound that does not repeat.
    Once,
    /// It fires with sound that repeats.
    Repeat,
}

/// <summary>What decides when alarms apply (LoopFollow's AlarmModeSource).</summary>
public enum AlarmModeSource
{
    /// Day and night by the clock: each alarm's activeOption, playSoundOption and repeatSoundOption.
    Clock,
    /// The alarm mode an iOS Focus selects on the phone: each alarm's level in that mode.
    Focus,
}

/// <summary>An alarm mode the user defined; <see cref="AlarmModes.DefaultId"/> is built in.</summary>
public sealed record AlarmMode(string Id, string Name, string? Icon = null);

public static class AlarmModes
{
    /// The built-in mode that applies when no Focus names a mode the phone has.
    public const string DefaultId = "default";

    /// <summary>
    /// The mode the hub uses for a device that reported <paramref name="reportedId"/>, given the
    /// modes of its alarm export: the reported mode when the export has it, otherwise Default.
    /// <c>Known</c> is false for a reported id the export does not have. No report is Default.
    /// </summary>
    public static (bool Known, string Effective) Resolve(string? reportedId, IReadOnlyList<AlarmMode>? modes)
    {
        if (reportedId is null or DefaultId) return (true, DefaultId);
        return modes?.Any(m => m.Id == reportedId) == true ? (true, reportedId) : (false, DefaultId);
    }

    /// The id of the Night mode LoopFollow creates when Focus is chosen.
    public const string NightId = "night";

    /// <summary>
    /// The alarm's level in <paramref name="modeId"/>, as LoopFollow's Alarm.level(inMode:): its
    /// level there, else its Default level, else repeat. A Temporary alarm has its Default level in
    /// every mode, where off and a missing entry are repeat. An alarm without levels has those its
    /// clock options give (<see cref="ClockModeLevels"/>); <paramref name="hasNight"/>: the
    /// configuration has the Night mode.
    /// </summary>
    public static AlarmModeLevel LevelIn(Alarm alarm, string modeId, bool hasNight)
    {
        var levels = alarm.ModeLevels ?? ClockModeLevels(alarm, hasNight);
        if (alarm.Type == AlarmType.Temporary)
            return levels.TryGetValue(DefaultId, out var own) && own != AlarmModeLevel.Off ? own : AlarmModeLevel.Repeat;
        if (levels.TryGetValue(modeId, out var level)) return level;
        return levels.TryGetValue(DefaultId, out var fallback) ? fallback : AlarmModeLevel.Repeat;
    }

    /// The configuration has the Night mode.
    public static bool HasNight(AlarmConfiguration config) => config.Modes?.Any(m => m.Id == NightId) == true;

    /// <summary>
    /// The level the clock options give for the day or night period (LoopFollow's
    /// Alarm.clockLevel(night:)): off when not active then, else silent when no sound then, else
    /// once when no repeat then, else repeat.
    /// </summary>
    public static AlarmModeLevel ClockLevel(Alarm alarm, bool night)
    {
        var active = alarm.ActiveOption switch
        {
            ActiveOption.Always => true,
            ActiveOption.Day => !night,
            _ => night,
        };
        if (!active) return AlarmModeLevel.Off;
        var plays = alarm.PlaySoundOption switch
        {
            PlaySoundOption.Always => true,
            PlaySoundOption.Never => false,
            PlaySoundOption.Day => !night,
            _ => night,
        };
        if (!plays) return AlarmModeLevel.Silent;
        return alarm.RepeatSoundOption switch
        {
            RepeatSoundOption.Always => AlarmModeLevel.Repeat,
            RepeatSoundOption.Never => AlarmModeLevel.Once,
            RepeatSoundOption.Day => night ? AlarmModeLevel.Once : AlarmModeLevel.Repeat,
            _ => night ? AlarmModeLevel.Repeat : AlarmModeLevel.Once,
        };
    }

    /// <summary>
    /// The levels the clock options give (LoopFollow's Alarm.clockModeLevels(hasNight:)): the day
    /// level in Default and, with a Night mode, the night level in Night. A Temporary alarm gets
    /// the louder of the two in Default, at least silent.
    /// </summary>
    public static Dictionary<string, AlarmModeLevel> ClockModeLevels(Alarm alarm, bool hasNight)
    {
        var day = ClockLevel(alarm, night: false);
        var night = ClockLevel(alarm, night: true);
        if (alarm.Type == AlarmType.Temporary)
        {
            var louder = day == AlarmModeLevel.Repeat || night == AlarmModeLevel.Repeat ? AlarmModeLevel.Repeat
                : day == AlarmModeLevel.Once || night == AlarmModeLevel.Once ? AlarmModeLevel.Once
                : AlarmModeLevel.Silent;
            return new() { [DefaultId] = louder };
        }
        var levels = new Dictionary<string, AlarmModeLevel> { [DefaultId] = day };
        if (hasNight) levels[NightId] = night;
        return levels;
    }
}
