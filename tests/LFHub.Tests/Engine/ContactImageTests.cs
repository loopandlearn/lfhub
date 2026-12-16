using System.Text.Json.Nodes;
using LFHub.Engine.Alarms;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// The values the Latest BG push carries for LoopFollow's contact images.
public class ContactImageTests
{
    private static async Task<EngineHarness> LatestBgAsync(bool contactImage, bool persistent = true,
        bool contactEnabled = false)
    {
        var h = new EngineHarness();
        h.AlarmDevice([Alarm.Create(AlarmType.Low)], edit: r =>
        {
            r.ClientSettings["persistentNotification"] = persistent;
            r.ClientSettings["contactEnabled"] = contactEnabled;
            if (contactImage) r.Settings["features"] = new JsonArray("receipts", "contactImage");
        });
        h.Readings(120, 125);
        await h.ReconcileAsync();
        await h.NewDataAsync();
        return h;
    }

    [Fact]
    public async Task AppWithTheFeature_GetsTheReadingsInTheLatestBgPush()
    {
        var h = await LatestBgAsync(contactImage: true);
        var contact = Assert.Single(h.Apns.LatestBgContacts);
        Assert.NotNull(contact);
        Assert.Equal(125, contact!["mgdl"]!.GetValue<int>());
        Assert.Equal(120, contact["previous"]!.GetValue<int>());
        Assert.NotNull(contact["at"]);
    }

    [Fact]
    public async Task ContactAlone_GetsAQuietLatestBgPush()
    {
        var h = await LatestBgAsync(contactImage: true, persistent: false, contactEnabled: true);
        Assert.NotNull(Assert.Single(h.Apns.LatestBgContacts));
        Assert.True(Assert.Single(h.Apns.LatestBgQuiet));
    }

    [Fact]
    public async Task PersistentNotification_StaysWithItsSound()
    {
        var h = await LatestBgAsync(contactImage: true, persistent: true, contactEnabled: true);
        Assert.False(Assert.Single(h.Apns.LatestBgQuiet));
    }

    [Fact]
    public async Task NeitherSetting_SendsNoLatestBg()
    {
        var h = await LatestBgAsync(contactImage: true, persistent: false, contactEnabled: false);
        Assert.Empty(h.Apns.LatestBg);
    }

    [Fact]
    public async Task AppWithoutTheFeature_GetsThePlainLatestBgPush()
    {
        var h = await LatestBgAsync(contactImage: false);
        Assert.Null(Assert.Single(h.Apns.LatestBgContacts));
    }
}
