using System.Net;
using System.Text.Json.Nodes;
using LFHub.Db;
using LFHub.Engine.State;
using LFHub.ICloud;
using LFHub.Tests.Fakes;
using Microsoft.Extensions.Time.Testing;

namespace LFHub.Tests.ICloud;

/// <summary>The calendar part of the iCloud writer against a calendar home and an address book in memory.</summary>
public sealed class CalendarWriterTests : IDisposable
{
    private const string Title = "Follow";
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(12);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero));
    private readonly FakeStore _store;
    private readonly FakeCardDav _cards = new();
    private readonly FakeCalDav _cal;
    private readonly ListLoggerFactory _logs = new();
    private readonly ICloudWriter _writer;
    private readonly Guid _device = Guid.NewGuid();
    private int _sgv = 120;
    private DateTime _readingAt;

    public CalendarWriterTests()
    {
        _store = new FakeStore(_time);
        _store.ICloud[_device] = new FakeStore.ICloudRow
        {
            Credentials = new ICloudCredentials(FakeICloud.AppleId, FakeICloud.Password),
            AddressBook = FakeCardDav.Book,
        };
        _cal = new FakeCalDav(_cards);
        _cal.Calendars["follow/"] = new FakeCalDav.Calendar { Name = Title };
        _cal.Calendars["work/"] = new FakeCalDav.Calendar { Name = "Work" };
        _writer = new ICloudWriter(_store, new ICloudDavClient(_cal), new FakeApns(), _logs, _time) { RemovalSpacing = TimeSpan.Zero };
        _readingAt = Now;
    }

    public void Dispose()
    {
        _cal.Dispose();
        _cards.Dispose();
        _logs.Dispose();
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;
    private FakeStore.ICloudRow Row => _store.ICloud[_device];
    private string EventPath(string calendar = "follow/") => FakeCalDav.EventPath(calendar, _device);

    private static ClientSettings Settings(string? title = Title, string source = "icloud", bool cards = false)
    {
        var json = new JsonObject
        {
            ["timeZone"] = "Europe/Stockholm",
            ["calendarSource"] = source,
            ["watchLine1"] = "%BG% %DIRECTION% %DELTA%",
            ["watchLine2"] = "I:%IOB%",
        };
        if (title is not null) json["calendarTitle"] = title;
        if (cards) json["contactNames"] = new JsonObject { ["BG"] = "LoopFollow - BG" };
        return ClientSettings.FromJson(json);
    }

    private ContactJob Job(ClientSettings? settings = null, bool cards = false, bool calendar = true, bool gone = false, double iob = 1.5)
    {
        var s = settings ?? Settings(cards: cards);
        var reading = new WatchReading(_readingAt, _sgv, 2, "Flat", iob);
        return new ContactJob(_device, null, cards ? WatchText.Cards(reading, s, s.Contact, Now, StaleAfter) : [], _readingAt,
            cards ? WatchText.Unnamed(s.Contact) : [])
        {
            Calendar = calendar ? CalendarText.Entry(reading, 20, "0.8", s, s.Calendar, Now, StaleAfter) : null,
            CalendarGone = gone,
        };
    }

    private async Task RunAsync(ContactJob? job = null)
    {
        _writer.Submit(job ?? Job());
        await _writer.ProcessPendingAsync(CancellationToken.None);
    }

    private void NextReading(int sgv, TimeSpan? after = null)
    {
        _time.Advance(after ?? TimeSpan.FromMinutes(5));
        _readingAt = Now;
        _sgv = sgv;
    }

    private List<string> Methods() => _cal.Requests.Select(r => r.Method).ToList();

    // MARK: Finding the calendar and writing the event

    [Fact]
    public async Task TheFirstWrite_DiscoversTheHome_FindsTheCalendarByTitle_AndPutsTheEvent()
    {
        await RunAsync();

        Assert.Equal(["PROPFIND", "PROPFIND", "PROPFIND", "PUT"], Methods());
        Assert.Equal("1", _cal.Requests[2].Depth);
        Assert.Equal(FakeCalDav.Home.AbsolutePath, _cal.Requests[2].Path);
        var ics = Assert.Single(_cal.Events, e => e.Key == EventPath()).Value;
        var lines = VCard.Unfold(ics);
        Assert.Contains($"UID:lfhub-{_device:D}@lfhub", lines);
        Assert.Contains("SUMMARY:120 → +2\\nI:1.5", lines);
        Assert.Contains("DTSTART;TZID=Europe/Stockholm:20261213T190000", lines);
        Assert.Contains("DTEND;TZID=Europe/Stockholm:20261213T191200", lines);

        Assert.Equal(new ICloudCalendarState(ICloudCalendarStates.Ok, 1), Row.Calendar);
        Assert.Equal(new ICloudCalendarRef(FakeCalDav.Home.AbsoluteUri, FakeCalDav.Home + "follow/", Title,
            "https://p42-caldav.icloud.com" + EventPath()), Row.CalendarRef);
        Assert.Equal(Now, Row.CalendarWroteAt);
        Assert.Equal(ICloudStatus.Ok, Row.Status);
        Assert.DoesNotContain(_logs.Logger.Lines, l => l.Contains(Title, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheNextReading_OverwritesTheSameEvent_WithoutLookingAgain()
    {
        await RunAsync();
        _cal.Requests.Clear();

        NextReading(130);
        await RunAsync();

        var put = Assert.Single(_cal.Requests);
        Assert.Equal(("PUT", EventPath()), (put.Method, put.Path));
        Assert.Contains("SUMMARY:130", Assert.Single(_cal.Events).Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValuesChangingBetweenReadings_AreNotWritten_AndReadingsComeAtMostEvery270Seconds()
    {
        await RunAsync();
        _cal.Requests.Clear();

        _time.Advance(TimeSpan.FromMinutes(1));
        await RunAsync(Job(iob: 3.2));
        Assert.Empty(_cal.Requests);

        NextReading(125, TimeSpan.FromMinutes(1));
        await RunAsync();
        Assert.Empty(_cal.Requests);

        NextReading(130, TimeSpan.FromMinutes(3));
        await RunAsync();
        Assert.Equal(["PUT"], Methods());
    }

    [Fact]
    public async Task CredentialsSetBeforeTheCalendar_HaveTheHomeDiscoveredOnce()
    {
        Row.CalendarRef = null;
        await RunAsync();
        NextReading(130);
        Row.CalendarRef = Row.CalendarRef! with { Calendar = null };
        _cal.Requests.Clear();

        await RunAsync();

        // The known home is listed again; no discovery.
        Assert.Equal(["PROPFIND", "PUT"], Methods());
        Assert.Equal(FakeCalDav.Home.AbsolutePath, _cal.Requests[0].Path);
    }

    [Fact]
    public async Task OnlyWritableEventCalendars_WithExactlyTheTitle_Count()
    {
        _cal.Calendars.Remove("follow/");
        _cal.Calendars["shared/"] = new FakeCalDav.Calendar { Name = Title, Writable = false };
        _cal.Calendars["tasks/"] = new FakeCalDav.Calendar { Name = Title, Components = ["VTODO"] };
        _cal.Calendars["inbox/"] = new FakeCalDav.Calendar { Name = Title, IsCalendar = false };
        _cal.Calendars["case/"] = new FakeCalDav.Calendar { Name = "follow" };
        _cal.Calendars["space/"] = new FakeCalDav.Calendar { Name = Title + " " };
        _cal.Calendars["mine/"] = new FakeCalDav.Calendar { Name = Title };

        await RunAsync();

        Assert.Equal([EventPath("mine/")], _cal.Events.Keys);
        Assert.Equal(new ICloudCalendarState(ICloudCalendarStates.Ok, 1), Row.Calendar);
    }

    [Fact]
    public async Task NoCalendarWithTheTitle_IsNotFound_AndHeldUntilTheChoiceChanges()
    {
        _cal.Calendars.Remove("follow/");

        await RunAsync();

        Assert.DoesNotContain("PUT", Methods());
        Assert.Equal(new ICloudCalendarState(ICloudCalendarStates.NotFound, 0), Row.Calendar);
        _cal.Requests.Clear();

        NextReading(130, TimeSpan.FromMinutes(4));
        await RunAsync();
        Assert.Empty(_cal.Requests);

        NextReading(135, TimeSpan.FromSeconds(30));
        await RunAsync(Job(Settings(title: "Work")));
        Assert.Equal(["PROPFIND", "PUT"], Methods());
        Assert.Equal(new ICloudCalendarState(ICloudCalendarStates.Ok, 1), Row.Calendar);
        Assert.Equal("Work", Row.CalendarRef!.Title);
    }

    [Fact]
    public async Task ACalendarNotFound_IsLookedForAgainAfterFiveMinutes()
    {
        _cal.Calendars.Remove("follow/");
        await RunAsync();
        _cal.Calendars["follow/"] = new FakeCalDav.Calendar { Name = Title };

        NextReading(130, ICloudWriter.CalendarRecheck);
        await RunAsync();

        Assert.Equal(new ICloudCalendarState(ICloudCalendarStates.Ok, 1), Row.Calendar);
    }

    [Fact]
    public async Task ACalendarNotFound_IsLookedForAgain_WhenTheDevicesSettingsArrive()
    {
        _cal.Calendars.Remove("follow/");
        await RunAsync();
        _cal.Calendars["follow/"] = new FakeCalDav.Calendar { Name = Title };

        _time.Advance(TimeSpan.FromMinutes(1));
        await RunAsync();
        Assert.Equal(ICloudCalendarStates.NotFound, Row.Calendar!.State);

        // The same settings again release the hold.
        _writer.ReleaseCalendarHold(_device);
        await RunAsync();
        Assert.Equal(new ICloudCalendarState(ICloudCalendarStates.Ok, 1), Row.Calendar);
    }

    [Fact]
    public async Task TwoCalendarsWithTheTitle_AreAmbiguous_AndNothingIsWritten()
    {
        _cal.Calendars["follow2/"] = new FakeCalDav.Calendar { Name = Title };

        await RunAsync();

        Assert.Empty(_cal.Events);
        Assert.Equal(new ICloudCalendarState(ICloudCalendarStates.Ambiguous, 2), Row.Calendar);
    }

    [Theory]
    [InlineData(null, "icloud", ICloudCalendarStates.NotFound)]
    [InlineData(Title, "other", ICloudCalendarStates.NotICloud)]
    public async Task NoCalendarChosen_OrOneOutsideICloud_SendsNothing(string? title, string source, string state)
    {
        await RunAsync(Job(Settings(title, source)));

        Assert.Empty(_cal.Requests);
        Assert.Equal(new ICloudCalendarState(state, 0), Row.Calendar);
        var saves = Row.CalendarSaves;

        // Nothing is held, and nothing unchanged is saved again.
        NextReading(130, TimeSpan.FromMinutes(1));
        await RunAsync(Job(Settings(title, source)));
        Assert.Empty(_cal.Requests);
        Assert.Equal(saves, Row.CalendarSaves);
        await RunAsync(Job(Settings(title: Title)));
        Assert.Single(_cal.Events);
    }

    [Fact]
    public async Task ADifferentCalendarChosen_GetsTheEvent_AndTheOldOneIsRemoved()
    {
        await RunAsync();
        _cal.Requests.Clear();

        NextReading(130);
        await RunAsync(Job(Settings(title: "Work")));

        Assert.Equal(["PROPFIND", "DELETE", "PUT"], Methods());
        Assert.Equal([EventPath("work/")], _cal.Events.Keys);
    }

    [Fact]
    public async Task AChoiceOutsideICloud_RemovesTheEventWritten()
    {
        await RunAsync();

        NextReading(130);
        await RunAsync(Job(Settings(source: "other")));

        Assert.Empty(_cal.Events);
        Assert.Equal(ICloudCalendarStates.NotICloud, Row.Calendar!.State);
        Assert.Null(Row.CalendarRef!.Event);
    }

    [Fact]
    public async Task ACalendarThatIsGone_IsLookedForAgain()
    {
        await RunAsync();
        _cal.Calendars.Remove("follow/");
        _cal.Events.Clear();
        _cal.Calendars["new/"] = new FakeCalDav.Calendar { Name = Title };
        _cal.Requests.Clear();

        NextReading(130);
        await RunAsync();

        Assert.Equal(["PUT", "PROPFIND", "PUT"], Methods());
        Assert.Equal([EventPath("new/")], _cal.Events.Keys);
        Assert.Equal(FakeCalDav.Home + "new/", Row.CalendarRef!.Calendar);
    }

    [Fact]
    public async Task OtherEventsInTheCalendar_AreNeverTouched()
    {
        var other = FakeCalDav.Home.AbsolutePath + "follow/appointment.ics";
        _cal.Events[other] = "BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n";

        await RunAsync();
        NextReading(130);
        await RunAsync();
        _time.Advance(StaleAfter);
        await RunAsync();
        await _writer.WriteStaleThenAsync(_device, ICloudWriter.StaleWriteLimit, () => Task.FromResult(true));

        Assert.Equal([other], _cal.Events.Keys);
        Assert.All(_cal.Requests.Where(r => r.Method is "PUT" or "DELETE"), r => Assert.Equal(EventPath(), r.Path));
    }

    // MARK: Removing the event

    [Fact]
    public async Task AStaleReading_RemovesTheEventOnce()
    {
        await RunAsync();
        _cal.Requests.Clear();

        _time.Advance(StaleAfter);
        await RunAsync();
        Assert.Equal([("DELETE", EventPath())], _cal.Requests.Select(r => (r.Method, r.Path)));
        Assert.Empty(_cal.Events);
        Assert.Null(Row.CalendarRef!.Event);

        _time.Advance(TimeSpan.FromMinutes(1));
        await RunAsync();
        Assert.Single(_cal.Requests);
    }

    [Fact]
    public async Task AFailedRemoval_IsNotTriedAgain_AndBacksNothingOff()
    {
        await RunAsync(Job(cards: true));
        _cal.Fail = r => r.Method == HttpMethod.Delete ? HttpStatusCode.ServiceUnavailable : null;

        _time.Advance(StaleAfter);
        await RunAsync(Job(cards: true));
        _time.Advance(TimeSpan.FromMinutes(1));
        await RunAsync(Job(cards: true));

        Assert.Equal(1, _cal.Count("DELETE"));
        Assert.Null(Row.CalendarRef!.Event);
        Assert.Equal(ICloudStatus.Ok, Row.Status);

        // The next fresh reading is written at once.
        _cal.Fail = null;
        NextReading(130, TimeSpan.Zero);
        await RunAsync(Job(cards: true));
        Assert.Single(_cal.Events);
    }

    [Fact]
    public async Task AnAppWithoutTheFeature_HasTheEventRemovedOnce()
    {
        await RunAsync();
        _cal.Requests.Clear();

        NextReading(130);
        await RunAsync(Job(calendar: false, gone: true));
        Assert.Equal(["DELETE"], Methods());
        Assert.Empty(_cal.Events);

        NextReading(135);
        await RunAsync(Job(calendar: false, gone: true));
        Assert.Single(_cal.Requests);
    }

    [Fact]
    public async Task TheCalendarTurnedOff_RemovesTheEventOnce_AndTheCardsGoOn()
    {
        await RunAsync(Job(cards: true));
        _cal.Requests.Clear();
        var cardWrites = _cards.Count("PUT");

        NextReading(130);
        await RunAsync(Job(cards: true, calendar: false, gone: true));
        NextReading(135);
        await RunAsync(Job(cards: true, calendar: false, gone: true));

        Assert.Equal(["DELETE"], Methods());
        Assert.Empty(_cal.Events);
        Assert.Equal(cardWrites + 2, _cards.Count("PUT"));
    }

    [Fact]
    public async Task RemovingTheCredentials_RemovesTheEvent_AlongWithTheStaleCards()
    {
        await RunAsync(Job(cards: true));
        var card = Assert.Single(_cards.Cards).Value.Version;

        var removed = await _writer.WriteStaleThenAsync(_device, ICloudWriter.StaleWriteLimit, () =>
        {
            _store.ICloud.Remove(_device);
            return Task.FromResult(true);
        });

        Assert.True(removed);
        Assert.Empty(_cal.Events);
        Assert.Equal(card + 1, Assert.Single(_cards.Cards).Value.Version);
    }

    [Fact]
    public async Task RemovingTheCredentials_RemovesTheEvent_WhenThereAreNoCards()
    {
        await RunAsync();

        await _writer.WriteStaleThenAsync(_device, ICloudWriter.StaleWriteLimit, () => Task.FromResult(true));

        Assert.Empty(_cal.Events);
        Assert.Equal(1, _cal.Count("DELETE"));
    }

    // MARK: Failures

    [Fact]
    public async Task A401FromTheCalendar_WithNoCardsWritten_CountsForTheDevice_OnceConfirmed()
    {
        _cal.Fail = _ => HttpStatusCode.Unauthorized;

        await RunAsync();
        Assert.NotEqual(ICloudStatus.Unauthorized, Row.Status);

        NextReading(130, ICloudWriter.UnauthorizedConfirm);
        await RunAsync();
        Assert.Equal(ICloudStatus.Unauthorized, Row.Status);
        _cal.Requests.Clear();
        var cardRequests = _cards.Requests.Count;

        NextReading(140);
        await RunAsync(Job(cards: true));
        Assert.Empty(_cal.Requests);
        Assert.Equal(cardRequests, _cards.Requests.Count);
    }

    [Fact]
    public async Task A401FromTheCalendar_WhileTheCardsAreWritten_IsTheCalendarsError()
    {
        _cal.Fail = _ => HttpStatusCode.Unauthorized;

        await RunAsync(Job(cards: true));
        NextReading(130, ICloudWriter.UnauthorizedConfirm + TimeSpan.FromMinutes(3));
        await RunAsync(Job(cards: true));

        Assert.Equal(ICloudStatus.Ok, Row.Status);
        Assert.Equal(ICloudCalendarStates.Error, Row.Calendar!.State);
        Assert.Equal(2, _cards.Count("PUT"));
        Assert.Contains(_logs.Logger.Lines, l => l.Contains("401 for the calendar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACalendarFailure_LeavesTheCardsWritten()
    {
        _cal.Fail = r => r.Method == HttpMethod.Put ? HttpStatusCode.ServiceUnavailable : null;
        _cal.RetryAfter = 600;

        await RunAsync(Job(cards: true));

        Assert.Single(_cards.Cards);
        Assert.Equal(new ICloudCardState(ICloudCardStates.Created, 0, 0, Now), Row.Cards["BG"]);
        Assert.Equal(ICloudStatus.Unreachable, Row.Status);
        var cardWrites = _cards.Count("PUT");

        // The calendar backs off; the cards go on.
        NextReading(130);
        _cal.Requests.Clear();
        await RunAsync(Job(cards: true));
        Assert.Equal(cardWrites + 1, _cards.Count("PUT"));
        Assert.Empty(_cal.Requests);
    }

    [Fact]
    public async Task ACalendarThatAnswersOtherwise_BacksOffTheCalendarAlone()
    {
        _cal.Fail = r => r.Method == HttpMethod.Put ? HttpStatusCode.Forbidden : null;

        await RunAsync(Job(cards: true));

        Assert.Equal(ICloudStatus.Ok, Row.Status);
        Assert.Single(_cards.Cards);
        Assert.Contains(_logs.Logger.Lines, l => l.Contains("Calendar write", StringComparison.Ordinal) && l.Contains("403", StringComparison.Ordinal));
        Assert.Equal(ICloudCalendarStates.Error, Row.Calendar!.State);
        Assert.Null(Row.CalendarRef!.Title);

        // The next try lists again and finds the calendar read-only.
        _cal.Fail = null;
        _cal.Calendars["follow/"].Writable = false;
        _cal.Requests.Clear();
        NextReading(130);
        await RunAsync(Job(cards: true));
        Assert.Equal(["PROPFIND"], Methods());
        Assert.Equal(new ICloudCalendarState(ICloudCalendarStates.NotFound, 0), Row.Calendar);
    }

    [Fact]
    public async Task ACalendarThatRefusesTheEventOtherwise_IsAnError_AndKeepsItsCalendar()
    {
        _cal.Fail = r => r.Method == HttpMethod.Put ? HttpStatusCode.Conflict : null;

        await RunAsync();

        Assert.Equal(ICloudCalendarStates.Error, Row.Calendar!.State);
        Assert.Equal(Title, Row.CalendarRef!.Title);
        _cal.Fail = null;
        _cal.Requests.Clear();
        NextReading(130);
        await RunAsync();
        Assert.Equal(["PUT"], Methods());
        Assert.Equal(ICloudCalendarStates.Ok, Row.Calendar!.State);
    }

    [Fact]
    public async Task ACardWriteThatThrows_LeavesTheCalendarWritten()
    {
        using var throwing = new ThrowingHandler();
        using var cal = new FakeCalDav(throwing);
        cal.Calendars["follow/"] = new FakeCalDav.Calendar { Name = Title };
        var writer = new ICloudWriter(_store, new ICloudDavClient(cal), new FakeApns(), _logs, _time);

        writer.Submit(Job(cards: true));
        await writer.ProcessPendingAsync(CancellationToken.None);

        Assert.Single(cal.Events);
        Assert.Equal(ICloudCalendarStates.Ok, Row.Calendar!.State);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("broken");
    }

    [Fact]
    public async Task ACardFailure_DoesNotHoldBackTheCalendar()
    {
        _cards.Fail = _ => HttpStatusCode.ServiceUnavailable;
        _cards.RetryAfter = 600;

        await RunAsync(Job(cards: true));
        Assert.Single(_cal.Events);
        Assert.Equal(ICloudStatus.Unreachable, Row.Status);

        // While the cards back off, the calendar is still written.
        NextReading(130, TimeSpan.FromSeconds(270));
        var cardRequests = _cards.Requests.Count;
        await RunAsync(Job(cards: true));
        Assert.Equal(cardRequests, _cards.Requests.Count);
        Assert.Contains("SUMMARY:130", Assert.Single(_cal.Events).Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutATimeZone_NoEventIsWritten_ButAnEventGoneIsStillRemoved()
    {
        await RunAsync();

        NextReading(130);
        await RunAsync(new ContactJob(_device, null, [], _readingAt, [], NoTimeZone: true) { CalendarGone = true });

        Assert.Empty(_cal.Events);
        Assert.Equal(ICloudStatus.NoTimeZone, Row.Status);
    }

    [Fact]
    public async Task TheCardsAlone_AreWrittenAsBefore()
    {
        await RunAsync(Job(cards: true, calendar: false));

        Assert.Single(_cards.Cards);
        Assert.Empty(_cal.Requests);
        Assert.Null(Row.Calendar);
        Assert.Equal(0, Row.CalendarSaves);
    }

    [Fact]
    public async Task NewCredentials_StartTheCalendarOver()
    {
        await RunAsync();
        Row.Generation++;
        Row.CalendarRef = null;
        Row.Calendar = null;
        // As setting credentials does.
        _writer.Forget(_device);
        _cal.Requests.Clear();

        _time.Advance(TimeSpan.FromMinutes(1));
        await RunAsync();

        Assert.Equal(["PROPFIND", "PROPFIND", "PROPFIND", "PUT"], Methods());
    }

    [Fact]
    public async Task ACalendarHeld_IsLookedForAgain_UnderNewCredentials()
    {
        _cal.Calendars.Remove("follow/");
        await RunAsync(Job(cards: true));
        Assert.Equal(ICloudCalendarStates.NotFound, Row.Calendar!.State);
        _cal.Calendars["follow/"] = new FakeCalDav.Calendar { Name = Title };
        Row.Generation++;
        _cal.Requests.Clear();

        // The cards' write reads the account and finds the new generation while the calendar is held.
        NextReading(130, TimeSpan.FromSeconds(270));
        await RunAsync(Job(cards: true));

        Assert.Equal(["PROPFIND", "PUT"], Methods());
        Assert.Equal(ICloudCalendarStates.Ok, Row.Calendar!.State);
    }
}
