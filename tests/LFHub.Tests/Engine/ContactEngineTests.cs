using System.Diagnostics;
using System.Text.Json.Nodes;
using LFHub.Engine.Alarms;
using LFHub.ICloud;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// <summary>The engine hands the contact writer what the cards should show and never waits on iCloud.</summary>
public sealed class ContactEngineTests : IDisposable
{
    private readonly EngineHarness _h = new();
    private readonly FakeCardDav _dav = new();
    private readonly ICloudWriter _writer;

    public ContactEngineTests()
    {
        _writer = new ICloudWriter(_h.Store, new ICloudDavClient(_dav), _h.Apns, _h.Logs, _h.Time) { RemovalSpacing = TimeSpan.Zero };
        _h.UseContacts(_writer);
    }

    public void Dispose()
    {
        _dav.Hang?.TrySetResult();
        _dav.Dispose();
    }

    private FakeStore.Row ContactDevice(Alarm? alarm = null, JsonArray? features = null, bool contact = true, bool zone = true)
    {
        var row = _h.AlarmDevice(alarm is null ? [] : [alarm], edit: r =>
        {
            r.Settings = new JsonObject
            {
                ["alarms"] = alarm is not null,
                ["contact"] = contact,
                ["features"] = features ?? new JsonArray("receipts", "icloudContact"),
            };
            r.ClientSettings = new JsonObject
            {
                ["contactNames"] = new JsonObject { ["BG"] = "LoopFollow - BG" },
                ["timeZone"] = zone ? "UTC" : null,
            };
        });
        _h.Store.ICloud[row.Id] = new FakeStore.ICloudRow
        {
            Credentials = new ICloudCredentials(FakeICloud.AppleId, FakeICloud.Password),
            AddressBook = FakeCardDav.Book,
        };
        return row;
    }

    [Fact]
    public async Task AHangingICloud_DoesNotDelayTheAlarm()
    {
        var low = Alarm.Create(AlarmType.Low);
        ContactDevice(low);
        _dav.Hang = new TaskCompletionSource();
        using var stop = new CancellationTokenSource();
        var worker = _writer.RunAsync(stop.Token);

        _h.Readings(90, 70);
        await _h.ReconcileAsync();
        var clock = Stopwatch.StartNew();
        await _h.NewDataAsync();
        clock.Stop();

        Assert.Equal(low.Id, Assert.Single(_h.Apns.Alarms).AlarmId);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"the evaluation took {clock.Elapsed}");
        // The writer is in iCloud, still waiting.
        await WaitForAsync(() => _dav.Requests.Count > 0);
        Assert.False(_dav.Hang.Task.IsCompleted);

        // Further readings are evaluated while it waits.
        _h.NextReading(65);
        clock.Restart();
        await _h.NewDataAsync();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"the evaluation took {clock.Elapsed}");

        await stop.CancelAsync();
        await worker;
    }

    [Fact]
    public async Task ADeviceWithContactsOn_GetsItsCardWritten()
    {
        var device = ContactDevice();
        _h.Readings(120, 125);
        await _h.ReconcileAsync();
        await _h.NewDataAsync();
        await _writer.ProcessPendingAsync(CancellationToken.None);

        var card = Assert.Single(_dav.Cards).Value.Text;
        Assert.Equal("LoopFollow - BG", VCard.GivenName(card));
        Assert.Equal("ok", _h.Store.ICloud[device.Id].Status);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WithoutTheSettingOrTheFeature_NothingIsWritten(bool contact, bool feature)
    {
        ContactDevice(features: feature ? new JsonArray("icloudContact") : new JsonArray("receipts"), contact: contact);
        _h.Readings(120, 125);
        await _h.ReconcileAsync();
        await _h.NewDataAsync();
        await _writer.ProcessPendingAsync(CancellationToken.None);

        Assert.Empty(_dav.Requests);
    }

    [Fact]
    public async Task WithoutATimeZone_NothingIsWritten_AndTheStatusSaysWhy()
    {
        var device = ContactDevice(zone: false);
        _h.Readings(120, 125);
        await _h.ReconcileAsync();
        await _h.NewDataAsync();
        await _writer.ProcessPendingAsync(CancellationToken.None);

        Assert.Empty(_dav.Requests);
        Assert.Equal(LFHub.Db.ICloudStatus.NoTimeZone, _h.Store.ICloud[device.Id].Status);
    }

    [Fact]
    public async Task TheReadingTurningStale_WritesTheStaleImage()
    {
        ContactDevice();
        _h.Readings(120, 125);
        await _h.ReconcileAsync();
        await _h.NewDataAsync();
        await _writer.ProcessPendingAsync(CancellationToken.None);
        var fresh = Assert.Single(_dav.Cards).Value.Version;

        await _h.TicksAsync(TimeSpan.FromMinutes(12));
        await _writer.ProcessPendingAsync(CancellationToken.None);

        var card = Assert.Single(_dav.Cards).Value;
        Assert.Equal(fresh + 1, card.Version);
        var stale = ContactImageRenderer.Shared.Png(new ContactFrame("", [], 0, 0, 0, "12:00", true));
        Assert.Contains(Convert.ToBase64String(stale), string.Concat(VCard.Unfold(card.Text)));
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), "timed out");
            await Task.Delay(10);
        }
    }
}
