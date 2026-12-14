using System.Text.Json.Nodes;
using LFHub.ICloud;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.Engine;

/// <summary>The engine hands the writer the device's calendar event next to its contact cards.</summary>
public sealed class CalendarEngineTests : IDisposable
{
    private readonly EngineHarness _h = new();
    private readonly FakeCardDav _cards = new();
    private readonly FakeCalDav _cal;
    private readonly ICloudWriter _writer;

    public CalendarEngineTests()
    {
        _cal = new FakeCalDav(_cards);
        _cal.Calendars["follow/"] = new FakeCalDav.Calendar { Name = "Follow" };
        _writer = new ICloudWriter(_h.Store, new ICloudDavClient(_cal), _h.Apns, _h.Logs, _h.Time) { RemovalSpacing = TimeSpan.Zero };
        _h.UseContacts(_writer);
    }

    public void Dispose()
    {
        _cal.Dispose();
        _cards.Dispose();
    }

    private static JsonObject DeviceSettings(bool calendar, bool calendarFeature, bool contact = false) => new()
    {
        ["contact"] = contact,
        ["calendar"] = calendar,
        ["features"] = calendarFeature
            ? new JsonArray("receipts", "icloudContact", "icloudCalendar")
            : new JsonArray("receipts", "icloudContact"),
    };

    private FakeStore.Row Device(bool calendar = true, bool calendarFeature = true, bool contact = false)
    {
        var row = _h.AddDevice(r =>
        {
            r.Settings = DeviceSettings(calendar, calendarFeature, contact);
            r.ClientSettings = new JsonObject
            {
                ["contactNames"] = new JsonObject { ["BG"] = "LoopFollow - BG" },
                ["timeZone"] = "UTC",
                ["calendarTitle"] = "Follow",
                ["calendarSource"] = "icloud",
            };
        });
        _h.Store.ICloud[row.Id] = new FakeStore.ICloudRow
        {
            Credentials = new ICloudCredentials(FakeICloud.AppleId, FakeICloud.Password),
            AddressBook = FakeCardDav.Book,
        };
        return row;
    }

    private async Task NewReadingAsync()
    {
        await _h.NewDataAsync();
        await _writer.ProcessPendingAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ADeviceWithTheCalendarOn_GetsItsEvent()
    {
        var device = Device();
        _h.Readings(120, 125);
        await _h.ReconcileAsync();
        await NewReadingAsync();

        var ics = Assert.Single(_cal.Events).Value;
        Assert.Contains("SUMMARY:125 → +5 \\nC: I: B:", VCard.Unfold(ics));
        Assert.Contains($"UID:lfhub-{device.Id:D}@lfhub", VCard.Unfold(ics));
        Assert.Equal("ok", _h.Store.ICloud[device.Id].Calendar!.State);
        Assert.Empty(_cards.Requests);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WithoutTheSettingOrTheFeature_NoEventIsWritten(bool calendar, bool feature)
    {
        Device(calendar, feature, contact: true);
        _h.Readings(120, 125);
        await _h.ReconcileAsync();
        await NewReadingAsync();

        Assert.Empty(_cal.Requests);
        Assert.Single(_cards.Cards);
    }

    [Fact]
    public async Task TheReadingTurningStale_RemovesTheEvent()
    {
        Device();
        _h.Readings(120, 125);
        await _h.ReconcileAsync();
        await NewReadingAsync();

        await _h.TicksAsync(TimeSpan.FromMinutes(12));
        await _writer.ProcessPendingAsync(CancellationToken.None);

        Assert.Empty(_cal.Events);
        Assert.Equal(1, _cal.Count("DELETE"));
    }

    [Fact]
    public async Task TheSettingTurningOff_RemovesTheEventOnce()
    {
        var device = Device();
        _h.Readings(120, 125);
        await _h.ReconcileAsync();
        await NewReadingAsync();

        device.Settings = DeviceSettings(calendar: false, calendarFeature: true);
        await _h.ReconcileAsync();
        _h.NextReading(130);
        await NewReadingAsync();
        _h.NextReading(135);
        await NewReadingAsync();

        Assert.Empty(_cal.Events);
        Assert.Equal(1, _cal.Count("DELETE"));
    }

    [Fact]
    public async Task TheAppDroppingTheFeature_RemovesTheEventOnce()
    {
        var device = Device();
        _h.Readings(120, 125);
        await _h.ReconcileAsync();
        await NewReadingAsync();

        device.Settings = DeviceSettings(calendar: true, calendarFeature: false);
        await _h.ReconcileAsync();
        _h.NextReading(130);
        await NewReadingAsync();
        _h.NextReading(135);
        await NewReadingAsync();

        Assert.Empty(_cal.Events);
        Assert.Equal(1, _cal.Count("DELETE"));
    }

    [Fact]
    public async Task ContactsAndCalendar_AreWrittenTogether()
    {
        var device = Device(contact: true);
        _h.Readings(120, 125);
        await _h.ReconcileAsync();
        await NewReadingAsync();

        Assert.Single(_cards.Cards);
        Assert.Single(_cal.Events);
        Assert.Equal("ok", _h.Store.ICloud[device.Id].Status);
    }
}
