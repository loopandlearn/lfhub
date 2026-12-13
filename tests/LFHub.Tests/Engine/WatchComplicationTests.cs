using LFHub.Apns;
using LFHub.Db;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// The engine's WidgetKit pushes to the Apple Watch BG complication.
public class WatchComplicationTests
{
    private static async Task<(EngineHarness H, FakeStore.Row Device)> RegisteredAsync(bool registered = true)
    {
        var h = new EngineHarness();
        var device = h.AddDevice(r =>
        {
            if (registered) r.WatchComplication = new WatchComplicationPush("widget-token", "org.example.app.watchkitapp");
        });
        h.Readings(120, 125);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        return (h, device);
    }

    [Fact]
    public async Task NewReading_PushesTheComplicationOnce()
    {
        var (h, _) = await RegisteredAsync();
        var push = Assert.Single(h.Apns.Widgets);
        Assert.Equal("widget-token", push.Token);
        Assert.Equal("org.example.app.watchkitapp", push.BundleId);

        await h.TicksAsync(TimeSpan.FromMinutes(4));
        Assert.Single(h.Apns.Widgets);

        h.NextReading(131);
        await h.NewDataAsync();
        Assert.Equal(2, h.Apns.Widgets.Count);
    }

    [Fact]
    public async Task WithoutRegistration_NothingIsPushed()
    {
        var (h, _) = await RegisteredAsync(registered: false);
        Assert.Empty(h.Apns.Widgets);
    }

    [Fact]
    public async Task GoneToken_IsDropped()
    {
        var h = new EngineHarness();
        h.Apns.Result = new PushResult(false, "410 Unregistered", true, 410);
        var device = h.AddDevice(r => r.WatchComplication = new WatchComplicationPush("widget-token", "org.example.app.watchkitapp"));
        h.Readings(120, 125);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        Assert.Single(h.Apns.Widgets);
        Assert.Null(device.WatchComplication);
    }
}
