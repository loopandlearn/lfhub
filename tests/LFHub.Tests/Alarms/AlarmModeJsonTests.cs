using System.Text.Json.Nodes;
using LFHub.Engine;
using LFHub.Engine.Alarms;

namespace LFHub.Tests.Alarms;

/// The export's alarm mode keys: modeSource, modes and modeLevels, all optional.
public class AlarmModeJsonTests
{
    private static readonly string Export =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AlarmSettings", "export.json"));

    /// The fixture with Focus chosen, three modes and levels on the first two alarms.
    private static JsonNode FocusExport()
    {
        var node = JsonNode.Parse(Export)!;
        var cfg = node["alarmConfiguration"]!.AsObject();
        cfg["modeSource"] = "focus";
        cfg["modes"] = JsonNode.Parse("""
            [{"id":"default","name":"Default","icon":"bell"},
             {"id":"night","name":"Night","icon":"moon"},
             {"id":"5B0E1A2C-0000-0000-0000-000000000001","name":"Weekend"}]
            """);
        node["alarms"]![0]!["modeLevels"] = JsonNode.Parse("""{"default":"repeat","night":"silent","5B0E1A2C-0000-0000-0000-000000000001":"off"}""");
        node["alarms"]![1]!["modeLevels"] = JsonNode.Parse("""{"default":"once"}""");
        return node;
    }

    [Fact]
    public void ExportWithoutModeKeys_IsClockWithNoLevels()
    {
        var (alarms, cfg) = AlarmSettingsJson.Parse(Export);
        Assert.Null(cfg.ModeSource);
        Assert.Null(cfg.Modes);
        Assert.False(cfg.FollowsFocus);
        Assert.All(alarms, a => Assert.Null(a.ModeLevels));
        var written = JsonNode.Parse(AlarmSettingsJson.Serialize(alarms, cfg, "5.0.0"))!;
        Assert.Null(written["alarmConfiguration"]!["modeSource"]);
        Assert.Null(written["alarmConfiguration"]!["modes"]);
        Assert.All(written["alarms"]!.AsArray(), a => Assert.Null(a!["modeLevels"]));
    }

    [Fact]
    public void ModeKeys_AreReadAndRoundTrip()
    {
        var json = FocusExport().ToJsonString();
        var (alarms, cfg) = AlarmSettingsJson.Parse(json);

        Assert.Equal(AlarmModeSource.Focus, cfg.ModeSource);
        Assert.True(cfg.FollowsFocus);
        Assert.Equal(["default", "night", "5B0E1A2C-0000-0000-0000-000000000001"], cfg.Modes!.Select(m => m.Id));
        Assert.Equal(new AlarmMode("night", "Night", "moon"), cfg.Modes![1]);
        Assert.Null(cfg.Modes![2].Icon);
        Assert.Equal(AlarmModeLevel.Repeat, alarms[0].ModeLevels!["default"]);
        Assert.Equal(AlarmModeLevel.Silent, alarms[0].ModeLevels!["night"]);
        Assert.Equal(AlarmModeLevel.Off, alarms[0].ModeLevels!["5B0E1A2C-0000-0000-0000-000000000001"]);
        Assert.Equal(AlarmModeLevel.Once, alarms[1].ModeLevels!["default"]);
        Assert.Null(alarms[2].ModeLevels);

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(AlarmSettingsJson.Serialize(alarms, cfg, "5.0.0"))));
    }

    [Fact]
    public void UnknownLevel_IsRepeatAndCounted()
    {
        var node = JsonNode.Parse(Export)!;
        node["alarms"]![0]!["modeLevels"] = JsonNode.Parse("""{"default":"vibrate","night":7,"day":null,"x":"off"}""");
        var (alarms, _) = AlarmSettingsJson.ParseLenient(node.ToJsonString(), out var skipped, out var unknown);
        Assert.Equal(0, skipped);
        Assert.Equal(3, unknown);
        Assert.Equal(26, alarms.Count);
        Assert.Equal(AlarmModeLevel.Repeat, alarms[0].ModeLevels!["default"]);
        Assert.Equal(AlarmModeLevel.Repeat, alarms[0].ModeLevels!["night"]);
        Assert.Equal(AlarmModeLevel.Repeat, alarms[0].ModeLevels!["day"]);
        Assert.Equal(AlarmModeLevel.Off, alarms[0].ModeLevels!["x"]);

        Assert.True(HubEngine.TryParseAlarms(node.ToJsonString(), out _, out _, out var counted, out _));
        Assert.Equal(3, counted);
    }

    [Fact]
    public void UnknownSourceAndMalformedKeys_SkipNothing()
    {
        var node = FocusExport();
        node["alarmConfiguration"]!["modeSource"] = "calendar";
        node["alarmConfiguration"]!["modes"]!.AsArray().Add(JsonNode.Parse("""{"name":"No id"}"""));
        node["alarmConfiguration"]!["modes"]!.AsArray().Add(JsonNode.Parse("""{"id":"night","name":"Twice"}"""));
        node["alarmConfiguration"]!["modes"]!.AsArray().Add(JsonNode.Parse("""{"id":3,"name":"Number"}"""));
        node["alarms"]![2]!["modeLevels"] = "loud";
        var (alarms, cfg) = AlarmSettingsJson.ParseLenient(node.ToJsonString(), out var skipped);
        Assert.Equal(0, skipped);
        Assert.Equal(26, alarms.Count);
        Assert.Null(cfg.ModeSource);
        Assert.False(cfg.FollowsFocus);
        Assert.Equal(3, cfg.Modes!.Count);
        Assert.Equal("Night", cfg.Modes!.Single(m => m.Id == "night").Name);
        Assert.Null(alarms[2].ModeLevels);
    }

    [Fact]
    public void ClockSource_RoundTrips()
    {
        var node = JsonNode.Parse(Export)!;
        node["alarmConfiguration"]!["modeSource"] = "clock";
        var (alarms, cfg) = AlarmSettingsJson.Parse(node.ToJsonString());
        Assert.Equal(AlarmModeSource.Clock, cfg.ModeSource);
        Assert.False(cfg.FollowsFocus);
        Assert.True(JsonNode.DeepEquals(node, JsonNode.Parse(AlarmSettingsJson.Serialize(alarms, cfg, "5.0.0"))));
    }

    [Theory]
    [InlineData(null, true, "default")]
    [InlineData("default", true, "default")]
    [InlineData("night", true, "night")]
    [InlineData("deleted", false, "default")]
    public void Resolve_KnownModeElseDefault(string? reported, bool known, string effective)
    {
        AlarmMode[] modes = [new("default", "Default"), new("night", "Night")];
        Assert.Equal((known, effective), AlarmModes.Resolve(reported, modes));
    }

    [Fact]
    public void Resolve_WithoutModesIsDefault()
    {
        Assert.Equal((false, "default"), AlarmModes.Resolve("night", null));
        Assert.Equal((true, "default"), AlarmModes.Resolve(null, null));
    }
}
