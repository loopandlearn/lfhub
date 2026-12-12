using LFHub.Engine;
using LFHub.Engine.Alarms;
using static LFHub.Tests.Alarms.AlarmTestKit;

namespace LFHub.Tests.Alarms;

/// BG thresholds and readings are compared at the precision shown in the unit (BGDisplayPrecisionTests.swift).
public class DisplayPrecisionTests
{
    private static readonly DateTime Now = T0;

    [Theory]
    [InlineData(70.26, 71, true, true)] // 3.9 mmol/L picked, 71 mg/dL displays as 3.9
    [InlineData(70.26, 72, true, false)] // 72 displays as 4.0
    [InlineData(70.2, 71, true, true)] // 3.9 stored with a factor of 18
    [InlineData(70.26, 70, false, true)] // in mg/dL the line displays as 70
    [InlineData(70.26, 71, false, false)]
    public void Low_FiresWhenTheReadingDisplaysAtOrBelowTheLine(double below, int sgv, bool mmol, bool fires)
    {
        var low = A(AlarmType.Low, a => { a.BelowBG = below; a.PersistentMinutes = 0; a.PredictiveMinutes = 0; });
        Assert.Equal(fires, Fires(Eval([low], Data(Now, [sgv + 5, sgv]), Now, mmol: mmol), low));
    }

    [Theory]
    [InlineData(180.16, 180, true, true)] // 10.0 mmol/L picked, 180 mg/dL displays as 10.0
    [InlineData(180.16, 179, true, false)] // 179 displays as 9.9
    [InlineData(180.16, 180, false, true)]
    [InlineData(180.6, 180, false, false)] // displays as 181 in mg/dL
    public void High_FiresWhenTheReadingDisplaysAtOrAboveTheLine(double above, int sgv, bool mmol, bool fires)
    {
        var high = A(AlarmType.High, a => { a.AboveBG = above; a.PersistentMinutes = 0; });
        Assert.Equal(fires, Fires(Eval([high], Data(Now, [sgv - 5, sgv]), Now, mmol: mmol), high));
    }

    [Theory]
    [InlineData(10.81, true, true)] // 0.6 mmol/L picked, a 10 mg/dL drop displays as 0.6
    [InlineData(10.81, false, false)] // in mg/dL the rate displays as 11
    [InlineData(9, true, true)] // 0.5 mmol/L: a 10 mg/dL drop (0.6) is more
    public void FastDrop_ComparesEachDropAtDisplayPrecision(double delta, bool mmol, bool fires)
    {
        var drop = A(AlarmType.FastDrop, a => { a.Delta = delta; a.MonitoringWindow = 2; a.BelowBG = null; a.AboveBG = null; });
        Assert.Equal(fires, Fires(Eval([drop], Data(Now, [150, 140, 130]), Now, mmol: mmol), drop));
    }

    [Theory]
    [InlineData(10.81, true, true)]
    [InlineData(10.81, false, false)]
    public void FastRise_ComparesEachRiseAtDisplayPrecision(double delta, bool mmol, bool fires)
    {
        var rise = A(AlarmType.FastRise, a => { a.Delta = delta; a.MonitoringWindow = 2; a.BelowBG = null; a.AboveBG = null; });
        Assert.Equal(fires, Fires(Eval([rise], Data(Now, [130, 140, 150]), Now, mmol: mmol), rise));
    }

    [Fact]
    public void ActivationLimits_AreComparedAtDisplayPrecision()
    {
        // A Missed Bolus-style limit: the IOB alarm only fires while BG is at or below the line.
        var iob = A(AlarmType.Iob, a => { a.Threshold = 1; a.BelowBG = 70.26; });
        var data = Data(Now, [80, 71], d => d with { Iob = 5 });
        Assert.True(Fires(Eval([iob], data, Now, mmol: true), iob));
        Assert.False(Fires(Eval([iob], data, Now, mmol: false), iob));
    }

    [Theory]
    [InlineData(70.26, true, 3.9)]
    [InlineData(70.26, false, 70)]
    [InlineData(180.5, false, 181)]
    [InlineData(-10.81, true, -0.6)]
    public void ToDisplayPrecision_RoundsAsTheScreenShows(double mgdl, bool mmol, double expected) =>
        Assert.Equal(expected, GlucoseConversion.ToDisplayPrecision(mgdl, mmol), 10);
}
