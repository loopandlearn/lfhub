using System.Text.Json;
using LFHub.Api;
using LFHub.Db;
using LFHub.Engine.Alarms;

namespace LFHub.Tests.Api;

/// The generated serializers read and write stored rows exactly as System.Text.Json's reflection does.
public class HubJsonTests
{
    private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void AlarmState_MatchesReflectionBothWays()
    {
        var st = new AlarmState
        {
            CurrentAlarmId = Guid.Parse("00000000-0000-0000-0000-000000000007"),
            CurrentAlarmTitleOverride = "Low",
            LastBGAlarmTime = T0,
            LastBGChecked = T0.AddSeconds(5),
            LastCOBNotified = 12.5,
            LastOverrideStartNotified = T0.AddMinutes(-30),
            PendingFutureCarbs = [new PendingFutureCarb(T0.AddMinutes(20), 15, T0)],
        };
        var reflected = JsonSerializer.Serialize(st);
        Assert.Equal(reflected, JsonSerializer.Serialize(st, StoredJsonContext.Default.AlarmState));
        var back = JsonSerializer.Deserialize(reflected, StoredJsonContext.Default.AlarmState)!;
        Assert.Equal(reflected, JsonSerializer.Serialize(back));
    }

    [Fact]
    public void ActiveAlarm_MatchesReflectionBothWays()
    {
        var act = new ActiveAlarm(Guid.Parse("00000000-0000-0000-0000-000000000001"), "Low", "4.2 mmol/L", null,
            "Indeed", "drop", "category", Ring: true, Repeat: true, T0, T0.AddSeconds(30), "200",
            DisabledWhenFired: true, DeliveredAt: T0.AddSeconds(31));
        var reflected = JsonSerializer.Serialize(act, Web);
        Assert.Equal(reflected, JsonSerializer.Serialize(act, HubJsonContext.Default.ActiveAlarm));
        Assert.Equal(act, JsonSerializer.Deserialize(reflected, HubJsonContext.Default.ActiveAlarm));
    }

    [Fact]
    public void DisabledAlarmIds_MatchReflection()
    {
        List<Guid> ids = [Guid.Parse("00000000-0000-0000-0000-000000000002")];
        var reflected = JsonSerializer.Serialize(ids);
        Assert.Equal(reflected, JsonSerializer.Serialize(ids, StoredJsonContext.Default.ListGuid));
        Assert.Equal(ids, JsonSerializer.Deserialize(reflected, StoredJsonContext.Default.ListGuid));
    }
}
