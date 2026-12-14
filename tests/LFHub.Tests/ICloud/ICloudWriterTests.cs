using System.Net;
using System.Text.Json.Nodes;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine.State;
using LFHub.ICloud;
using LFHub.Tests.Fakes;
using Microsoft.Extensions.Time.Testing;

namespace LFHub.Tests.ICloud;

/// <summary>The contact writer against an address book in memory.</summary>
public sealed class ICloudWriterTests : IDisposable
{
    private const string BgName = "LoopFollow - BG";
    private const string IobName = "LoopFollow - IOB";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero));
    private readonly FakeStore _store;
    private readonly FakeApns _apns = new();
    private readonly FakeCardDav _dav = new();
    private readonly ListLoggerFactory _logs = new();
    private readonly ICloudWriter _writer;
    private readonly Guid _device = Guid.NewGuid();
    private readonly ApnsConfig _apnsConfig = new("device-token", "sandbox", "org.example.app", "TEAM000000", "KEY0000000", "unused");
    private int _sgv = 120;
    private DateTime _readingAt;

    public ICloudWriterTests()
    {
        _store = new FakeStore(_time);
        _store.ICloud[_device] = new FakeStore.ICloudRow
        {
            Credentials = new ICloudCredentials(FakeICloud.AppleId, FakeICloud.Password),
            AddressBook = FakeCardDav.Book,
        };
        _writer = new ICloudWriter(_store, new ICloudDavClient(_dav), _apns, _logs, _time) { RemovalSpacing = TimeSpan.Zero };
        _readingAt = Now;
    }

    public void Dispose()
    {
        _dav.Dispose();
        _logs.Dispose();
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;
    private FakeStore.ICloudRow Row => _store.ICloud[_device];

    private static ClientSettings Settings(bool iob = false) => ClientSettings.FromJson(new JsonObject
    {
        ["contactNames"] = new JsonObject { ["BG"] = BgName, ["IOB"] = IobName },
        ["contactIOB"] = iob ? "Separate" : "Off",
    });

    private ContactJob Job(ClientSettings? settings = null)
    {
        var s = settings ?? Settings();
        return new ContactJob(_device, _apnsConfig,
            WatchText.Cards(new WatchReading(_readingAt, _sgv, 2, "Flat", 1.5), s, s.Contact, Now, TimeSpan.FromMinutes(12)),
            _readingAt, WatchText.Unnamed(s.Contact));
    }

    private async Task RunAsync(ContactJob? job = null)
    {
        _writer.Submit(job ?? Job());
        await _writer.ProcessPendingAsync(CancellationToken.None);
    }

    /// A new reading five minutes on.
    private void NextReading(int sgv)
    {
        _time.Advance(TimeSpan.FromMinutes(5));
        _readingAt = Now;
        _sgv = sgv;
    }

    private string CardText(string path) => _dav.Cards[path].Text;

    private static string PhotoOf(string card) => VCard.Unfold(card).Single(l => l.StartsWith("PHOTO", StringComparison.Ordinal));

    // MARK: No card, one card

    [Fact]
    public async Task NoCard_OneIsMadeWithTheNameAndAnLfhubUid_AndReadBack()
    {
        await RunAsync();

        var (path, card) = Assert.Single(_dav.Cards);
        Assert.StartsWith("lfhub-", path);
        Assert.EndsWith(".vcf", path);
        Assert.Equal(BgName, VCard.GivenName(card.Text));
        Assert.Equal(path[..^4], VCard.Uid(card.Text));
        var put = _dav.Requests.Single(r => r.Method == "PUT");
        Assert.Equal("*", put.IfNoneMatch);
        Assert.Equal(["REPORT", "PUT", "GET"], _dav.Requests.Select(r => r.Method));
        Assert.Equal(ICloudStatus.Ok, Row.Status);
        Assert.True(Row.LastWrote);
        Assert.Equal(new ICloudCardState(ICloudCardStates.Created, 0, 0, Now), Row.Cards["BG"]);
        Assert.Equal(FakeCardDav.Book + path, Row.Refs["BG"].Href);
    }

    [Fact]
    public async Task OneCard_IsAdopted_OnlyItsPhotoChanges()
    {
        var original = FakeCardDav.LoopFollowCard("APP-UID", BgName).Replace("END:VCARD", "X-KEEP:1\r\nEND:VCARD");
        _dav.Add("APP-UID.vcf", original);
        _dav.Add("other.vcf", FakeCardDav.LoopFollowCard("O", "Someone else"));

        await RunAsync();

        Assert.Equal(2, _dav.Cards.Count);
        var written = VCard.Unfold(CardText("APP-UID.vcf"));
        Assert.Contains("X-KEEP:1", written);
        Assert.StartsWith("PHOTO;ENCODING=b;TYPE=PNG:", PhotoOf(CardText("APP-UID.vcf")));
        Assert.Equal(VCard.Unfold(original).Where(l => !l.StartsWith("PHOTO", StringComparison.Ordinal) && !l.StartsWith("X-IMAGE", StringComparison.Ordinal)),
            written.Where(l => !l.StartsWith("PHOTO", StringComparison.Ordinal)));
        Assert.Equal("\"v1\"", _dav.Requests.Single(r => r.Method == "PUT").IfMatch);
        Assert.Equal(new ICloudCardState(ICloudCardStates.Ok, 1, 0), Row.Cards["BG"]);
        Assert.Equal(new ICloudCardRef(FakeCardDav.Book + "APP-UID.vcf", "APP-UID", BgName), Row.Refs["BG"]);
        Assert.Equal(CardText("other.vcf"), FakeCardDav.LoopFollowCard("O", "Someone else"));
    }

    [Fact]
    public async Task AKnownCard_IsWrittenWithoutSearching_OverTheVersionWritten()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        await RunAsync();
        _dav.Requests.Clear();

        NextReading(130);
        await RunAsync();

        var put = Assert.Single(_dav.Requests);
        Assert.Equal("PUT", put.Method);
        Assert.Equal("\"v2\"", put.IfMatch);
    }

    [Fact]
    public async Task WithoutAnETagFromPut_TheCardIsReadBeforeTheNextWrite()
    {
        _dav.PutReturnsETag = false;
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        await RunAsync();
        _dav.Requests.Clear();

        NextReading(130);
        await RunAsync();

        Assert.Equal(["GET", "PUT"], _dav.Requests.Select(r => r.Method));
        Assert.Equal("\"v2\"", _dav.Requests[1].IfMatch);
    }

    [Fact]
    public async Task ACardChangedMeanwhile_IsReadAgainAndWrittenOnce()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        await RunAsync();
        // The app writes the card in between.
        _dav.Cards["APP-UID.vcf"].Version = 7;
        _dav.Requests.Clear();

        NextReading(130);
        await RunAsync();

        Assert.Equal(["PUT", "GET", "PUT"], _dav.Requests.Select(r => r.Method));
        Assert.Equal("\"v7\"", _dav.Requests[2].IfMatch);
        Assert.Equal(ICloudStatus.Ok, Row.Status);
    }

    [Fact]
    public async Task ACardThatKeepsChanging_IsLeftForTheNextReading()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        await RunAsync();
        _dav.Fail = r => r.Method == HttpMethod.Put ? HttpStatusCode.PreconditionFailed : null;
        _dav.Requests.Clear();

        NextReading(130);
        await RunAsync();

        Assert.Equal(["PUT", "GET", "PUT"], _dav.Requests.Select(r => r.Method));
        Assert.Equal(ICloudStatus.Ok, Row.Status);
        Assert.Equal(ICloudCardStates.Error, Row.Cards["BG"].State);
        Assert.Single(_dav.Cards);
    }

    [Fact]
    public async Task AKnownCardThatIsGone_IsLookedForByName_BeforeOneIsMade()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        await RunAsync();
        _dav.Cards.Remove("APP-UID.vcf");
        _dav.Add("NEW.vcf", FakeCardDav.LoopFollowCard("NEW", BgName));
        _dav.Requests.Clear();

        NextReading(130);
        await RunAsync();

        Assert.Equal(["PUT", "REPORT", "GET", "PUT"], _dav.Requests.Select(r => r.Method));
        Assert.Equal("NEW", Row.Refs["BG"].Uid);
        Assert.Single(_dav.Cards);
    }

    [Fact]
    public async Task AKnownAddressWithAnotherUid_IsNotWritten()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        await RunAsync();
        _writer.Forget(_device);
        _dav.Cards["APP-UID.vcf"].Text = FakeCardDav.LoopFollowCard("SOMEONE", "Mum");
        var mum = CardText("APP-UID.vcf");

        NextReading(130);
        await RunAsync();

        Assert.Equal(mum, CardText("APP-UID.vcf"));
        Assert.Equal(2, _dav.Cards.Count);
        Assert.Equal(ICloudCardStates.Created, Row.Cards["BG"].State);
    }

    [Fact]
    public async Task AMadeCardGoneWithinADay_IsMissing_AndNoOtherIsMade()
    {
        await RunAsync();
        _dav.Cards.Clear();

        NextReading(130);
        await RunAsync();

        Assert.Empty(_dav.Cards);
        Assert.Equal(ICloudCardStates.Missing, Row.Cards["BG"].State);
        _dav.Requests.Clear();
        NextReading(140);
        await RunAsync();
        Assert.Empty(_dav.Requests);

        _time.Advance(TimeSpan.FromDays(1));
        NextReading(150);
        await RunAsync();
        Assert.Single(_dav.Cards);
        Assert.Equal(ICloudCardStates.Created, Row.Cards["BG"].State);
    }

    [Fact]
    public async Task ACutOffListing_MakesNoCard()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        _dav.TruncateReportAt = 300;

        await RunAsync();

        Assert.DoesNotContain(_dav.Requests, r => r.Method == "PUT");
        Assert.Equal(ICloudStatus.Unreachable, Row.Status);
        Assert.Empty(Row.Refs);
    }

    [Fact]
    public async Task AListingThatAnswersOddly_MakesNoCard()
    {
        _dav.Fail = r => r.Method.Method == "REPORT" ? HttpStatusCode.OK : null;

        await RunAsync();

        Assert.Single(_dav.Requests);
        Assert.Empty(_dav.Cards);
    }

    // MARK: Duplicates

    private void Duplicates(int count, Func<int, string>? text = null)
    {
        for (var i = 0; i < count; i++)
            _dav.Add($"dup-{i:D4}.vcf", text?.Invoke(i) ?? FakeCardDav.LoopFollowCard($"DUP-{i}", BgName));
    }

    [Fact]
    public async Task Duplicates_TheNewestIsKept_WrittenFirst_TheOthersRemoved()
    {
        Duplicates(4);
        // The second is the newest.
        _dav.Cards["dup-0001.vcf"].Modified = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);

        await RunAsync();

        Assert.Equal(["dup-0001.vcf"], _dav.Cards.Keys);
        Assert.StartsWith("PHOTO;ENCODING=b;TYPE=PNG:", PhotoOf(CardText("dup-0001.vcf")));
        var methods = _dav.Requests.Select(r => r.Method + " " + r.Path[FakeCardDav.Book.AbsolutePath.Length..]).ToList();
        var put = methods.IndexOf("PUT dup-0001.vcf");
        Assert.True(put >= 0);
        Assert.All(methods.Where(m => m.StartsWith("DELETE", StringComparison.Ordinal)), m => Assert.True(methods.IndexOf(m) > put));
        Assert.All(_dav.Requests.Where(r => r.Method == "DELETE"), r => Assert.Equal("\"v1\"", r.IfMatch));
        Assert.Equal(new ICloudCardState(ICloudCardStates.Ok, 4, 3), Row.Cards["BG"]);
        Assert.Equal("DUP-1", Row.Refs["BG"].Uid);
        Assert.Contains("Removed 3 duplicate BG contact cards", _logs.Logger.Text);
        Assert.DoesNotContain(BgName, _logs.Logger.Text);
    }

    [Fact]
    public async Task Duplicates_WithTheSameTime_KeepTheLatestRevThenTheLowestAddress()
    {
        var at = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        Duplicates(3, i => FakeCardDav.LoopFollowCard($"DUP-{i}", BgName).Replace("2026-11-30T10:00:00Z", i == 2 ? "2026-12-01T00:00:00Z" : "2026-11-30T10:00:00Z"));
        foreach (var card in _dav.Cards.Values) card.Modified = at;
        await RunAsync();
        Assert.Equal(["dup-0002.vcf"], _dav.Cards.Keys);

        _dav.Cards.Clear();
        _writer.Forget(_device);
        Row.Refs.Clear();
        Duplicates(3);
        foreach (var card in _dav.Cards.Values) card.Modified = at;
        NextReading(130);
        await RunAsync();
        Assert.Equal(["dup-0000.vcf"], _dav.Cards.Keys);
    }

    [Fact]
    public async Task Duplicates_WithAContactAmongThem_NothingIsWrittenOrRemoved()
    {
        Duplicates(3, i => i == 1
            ? FakeCardDav.LoopFollowCard("PHONE", BgName).Replace("END:VCARD", "TEL:+46700000000\r\nEND:VCARD")
            : FakeCardDav.LoopFollowCard($"DUP-{i}", BgName));
        var before = _dav.Cards.ToDictionary(c => c.Key, c => c.Value.Text);

        await RunAsync();

        Assert.Equal(before, _dav.Cards.ToDictionary(c => c.Key, c => c.Value.Text));
        Assert.DoesNotContain(_dav.Requests, r => r.Method is "PUT" or "DELETE");
        Assert.Equal(new ICloudCardState(ICloudCardStates.Ambiguous, 3, 0), Row.Cards["BG"]);
        Assert.Empty(Row.Refs);

        // Not searched again within the hour.
        _dav.Requests.Clear();
        NextReading(130);
        await RunAsync();
        Assert.Empty(_dav.Requests);
    }

    [Fact]
    public async Task Duplicates_ThatChangeBeforeRemoval_AreLeft_AndLookedAtAgainNextTime()
    {
        Duplicates(3);
        _dav.Fail = r => r.Method == HttpMethod.Delete && r.RequestUri!.AbsolutePath.EndsWith("dup-0001.vcf", StringComparison.Ordinal)
            ? HttpStatusCode.PreconditionFailed
            : null;

        await RunAsync();

        Assert.Equal(2, _dav.Cards.Count);
        Assert.Equal(new ICloudCardState(ICloudCardStates.Ok, 3, 1, CleanupPending: true), Row.Cards["BG"]);

        _dav.Fail = null;
        _dav.Requests.Clear();
        NextReading(130);
        await RunAsync();
        Assert.Equal("REPORT", _dav.Requests[0].Method);
        Assert.Single(_dav.Cards);
        Assert.Equal(new ICloudCardState(ICloudCardStates.Ok, 2, 2), Row.Cards["BG"]);
    }

    [Fact]
    public async Task Duplicates_AreRemovedAFewPerWrite_UntilOneIsLeft()
    {
        Duplicates(ICloudWriter.RemovalsPerWrite * 2 + 3);

        await RunAsync();
        Assert.Equal(ICloudWriter.RemovalsPerWrite + 3, _dav.Cards.Count);
        Assert.True(Row.Cards["BG"].CleanupPending);
        Assert.Equal(ICloudWriter.RemovalsPerWrite, _dav.Count("DELETE"));

        NextReading(130);
        await RunAsync();
        NextReading(140);
        await RunAsync();

        Assert.Single(_dav.Cards);
        Assert.Equal(ICloudWriter.RemovalsPerWrite * 2 + 2, Row.Cards["BG"].RemovedDuplicates);
        Assert.False(Row.Cards["BG"].CleanupPending);
    }

    [Fact]
    public async Task Duplicates_RemovalCutOffBy429_GoesOnAfterTheBackoff()
    {
        Duplicates(6);
        var deletes = 0;
        _dav.Fail = r => r.Method == HttpMethod.Delete && ++deletes == 3 ? HttpStatusCode.TooManyRequests : null;

        await RunAsync();

        Assert.Equal(4, _dav.Cards.Count);
        Assert.Equal(ICloudStatus.Throttled, Row.Status);
        Assert.Equal(new ICloudCardState(ICloudCardStates.Ok, 6, 2, CleanupPending: true), Row.Cards["BG"]);

        _dav.Fail = null;
        NextReading(130);
        await RunAsync();
        Assert.Single(_dav.Cards);
        Assert.Equal(5, Row.Cards["BG"].RemovedDuplicates);
        Assert.Equal(ICloudStatus.Ok, Row.Status);
    }

    [Fact]
    public async Task Duplicates_OverTheCap_NoneIsRemoved()
    {
        Duplicates(ICloudWriter.MaxMatches + 1);

        await RunAsync();

        Assert.Equal(ICloudWriter.MaxMatches + 1, _dav.Cards.Count);
        Assert.Equal(["REPORT"], _dav.Requests.Select(r => r.Method));
        Assert.Equal(ICloudCardStates.Ambiguous, Row.Cards["BG"].State);
    }

    [Fact]
    public async Task Duplicates_AreOnlyLookedForWhenACardIsAdopted()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        await RunAsync();
        Duplicates(2);

        NextReading(130);
        await RunAsync();

        Assert.Equal(3, _dav.Cards.Count);
    }

    // MARK: When cards are written

    [Fact]
    public async Task AnUnchangedImage_IsNotWritten_NorIsTheStoreRead()
    {
        await RunAsync();
        _dav.Requests.Clear();
        var reads = 0;
        _store.OnICloudRead = _ => reads++;

        await RunAsync();
        _time.Advance(TimeSpan.FromSeconds(30));
        await RunAsync();

        Assert.Empty(_dav.Requests);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task ACard_IsWrittenAtMostOnceInFiveMinutes_ThenWithTheLatestValue()
    {
        await RunAsync();
        _dav.Requests.Clear();

        _time.Advance(TimeSpan.FromMinutes(1));
        _readingAt = Now;
        _sgv = 125;
        await RunAsync();
        Assert.Empty(_dav.Requests);

        _time.Advance(TimeSpan.FromMinutes(4));
        _sgv = 127;
        await RunAsync();
        Assert.Single(_dav.Requests, r => r.Method == "PUT");
    }

    [Fact]
    public async Task TheReadingTurningStale_IsWrittenAtOnce_AndOnce()
    {
        await RunAsync();
        _time.Advance(TimeSpan.FromMinutes(11));
        await RunAsync();
        _dav.Requests.Clear();

        _time.Advance(TimeSpan.FromMinutes(1));
        await RunAsync();
        Assert.Single(_dav.Requests, r => r.Method == "PUT");

        _time.Advance(TimeSpan.FromMinutes(10));
        await RunAsync();
        Assert.Single(_dav.Requests, r => r.Method == "PUT");
    }

    [Fact]
    public async Task OnlyTheCardsWhoseImageChanged_AreWritten()
    {
        await RunAsync(Job(Settings(iob: true)));
        Assert.Equal(2, _dav.Cards.Count);
        _dav.Requests.Clear();

        _time.Advance(TimeSpan.FromMinutes(5));
        var dynamic = ClientSettings.FromJson(new JsonObject
        {
            ["contactNames"] = new JsonObject { ["BG"] = BgName, ["IOB"] = IobName },
            ["contactIOB"] = "Separate",
            ["contactColorMode"] = "Dynamic",
        });
        await RunAsync(Job(dynamic));

        var put = Assert.Single(_dav.Requests);
        Assert.Equal(Row.Refs["BG"].Href, "https://" + FakeCardDav.Book.Host + put.Path);
    }

    // MARK: Failures

    [Fact]
    public async Task Throttled_BacksOff_1_2_5_15_30Minutes()
    {
        _dav.Fail = _ => HttpStatusCode.TooManyRequests;
        await RunAsync();
        Assert.Equal(ICloudStatus.Throttled, Row.Status);
        foreach (var minutes in new[] { 1, 2, 5, 15, 30, 30 })
        {
            _time.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
            _dav.Requests.Clear();
            await RunAsync();
            Assert.Empty(_dav.Requests);

            _time.Advance(TimeSpan.FromSeconds(1));
            await RunAsync();
            Assert.NotEmpty(_dav.Requests);
        }
    }

    [Fact]
    public async Task RetryAfter_IsRespectedWhenLonger()
    {
        _dav.Fail = _ => HttpStatusCode.ServiceUnavailable;
        _dav.RetryAfter = 600;
        await RunAsync();
        Assert.Equal(ICloudStatus.Unreachable, Row.Status);
        _dav.Requests.Clear();

        _time.Advance(TimeSpan.FromMinutes(9));
        await RunAsync();
        Assert.Empty(_dav.Requests);
        _time.Advance(TimeSpan.FromMinutes(1));
        _dav.Fail = null;
        await RunAsync();
        Assert.NotEmpty(_dav.Requests);
        Assert.Equal(ICloudStatus.Ok, Row.Status);
    }

    [Fact]
    public async Task ATimeout_IsTriedAgainAfter30Seconds_ThenBacksOff()
    {
        var writer = new ICloudWriter(_store, new ICloudDavClient(_dav) { ListingTimeLimit = TimeSpan.FromMilliseconds(50) }, _apns, _logs, _time);
        _dav.Hang = new TaskCompletionSource();
        writer.Submit(Job());
        await writer.ProcessPendingAsync(CancellationToken.None);
        Assert.Equal(ICloudStatus.Unreachable, Row.Status);
        Assert.DoesNotContain("Exception", _logs.Logger.Text);

        _time.Advance(TimeSpan.FromSeconds(29));
        _dav.Requests.Clear();
        writer.Submit(Job());
        await writer.ProcessPendingAsync(CancellationToken.None);
        Assert.Empty(_dav.Requests);

        _time.Advance(TimeSpan.FromSeconds(1));
        writer.Submit(Job());
        await writer.ProcessPendingAsync(CancellationToken.None);
        Assert.Single(_dav.Requests);

        _time.Advance(TimeSpan.FromSeconds(30));
        _dav.Requests.Clear();
        writer.Submit(Job());
        await writer.ProcessPendingAsync(CancellationToken.None);
        Assert.Empty(_dav.Requests);
    }

    [Fact]
    public async Task Unauthorized_StopsWriting_AndSendsOneNotice()
    {
        _dav.Fail = _ => HttpStatusCode.Unauthorized;

        await UnauthorizeAsync();

        Assert.Equal(ICloudStatus.Unauthorized, Row.Status);
        Assert.NotNull(Row.NoticeSentAt);
        var notice = Assert.Single(_apns.Notices);
        Assert.Equal(ICloudWriter.UnauthorizedTitle, notice.Title);

        for (var i = 0; i < 4; i++)
        {
            NextReading(130 + i);
            _dav.Requests.Clear();
            await RunAsync();
            Assert.Empty(_dav.Requests);
        }
        Assert.Single(_apns.Notices);

        // A restarted hub does not notify again.
        var restarted = new ICloudWriter(_store, new ICloudDavClient(_dav), _apns, _logs, _time);
        restarted.Submit(Job());
        await restarted.ProcessPendingAsync(CancellationToken.None);
        Assert.Empty(_dav.Requests);
        Assert.Single(_apns.Notices);
    }

    [Fact]
    public async Task NewCredentials_AfterUnauthorized_WriteAgain()
    {
        _dav.Fail = _ => HttpStatusCode.Unauthorized;
        await UnauthorizeAsync();
        _dav.Fail = null;
        Row.Generation = 2;
        Row.Status = ICloudStatus.Pending;
        _writer.Forget(_device);

        NextReading(130);
        await RunAsync();

        Assert.Equal(ICloudStatus.Ok, Row.Status);
        Assert.Single(_dav.Cards);
    }

    [Fact]
    public async Task CredentialsChangedDuringTheWrite_NothingIsRecorded()
    {
        _store.OnICloudRead = _ => _dav.Fail = r =>
        {
            Row.Generation = 9;
            return null;
        };

        await RunAsync();

        Assert.Equal(0, Row.Saves);
        Assert.Equal(ICloudStatus.Pending, Row.Status);
    }

    [Fact]
    public async Task ADeviceWithoutCredentials_IsLookedUpEveryFiveMinutesAtMost()
    {
        _store.ICloud.Clear();
        var reads = 0;
        _store.OnICloudRead = _ => reads++;

        await RunAsync();
        _time.Advance(TimeSpan.FromMinutes(4));
        await RunAsync();
        Assert.Equal(1, reads);
        _time.Advance(TimeSpan.FromMinutes(1));
        await RunAsync();
        Assert.Equal(2, reads);
        Assert.Empty(_dav.Requests);
    }

    [Fact]
    public async Task Logs_CarryNoNamesAddressesOrCredentials()
    {
        Duplicates(3);
        await RunAsync();
        _dav.Fail = _ => HttpStatusCode.Unauthorized;
        NextReading(130);
        await UnauthorizeAsync();

        var log = _logs.Logger.Text;
        Assert.NotEmpty(log);
        foreach (var secret in new[] { BgName, "LoopFollow", FakeICloud.AppleId, FakeICloud.Password, FakeICloud.AccountId, "icloud.com", "dup-", "DUP-" })
            Assert.DoesNotContain(secret, log, StringComparison.OrdinalIgnoreCase);
    }

    /// Two 401s, the second after the wait that confirms the first.
    private async Task UnauthorizeAsync()
    {
        await RunAsync();
        _time.Advance(ICloudWriter.UnauthorizedConfirm);
        await RunAsync();
    }

    [Fact]
    public async Task OneUnauthorized_IsTriedAgain_AndOneSuccessClearsIt()
    {
        var fails = 1;
        _dav.Fail = _ => fails-- > 0 ? HttpStatusCode.Unauthorized : null;

        await RunAsync();
        Assert.NotEqual(ICloudStatus.Unauthorized, Row.Status);
        Assert.Empty(_apns.Notices);

        _time.Advance(TimeSpan.FromMinutes(1));
        _dav.Requests.Clear();
        await RunAsync();
        Assert.Empty(_dav.Requests);

        _time.Advance(TimeSpan.FromMinutes(1));
        await RunAsync();
        Assert.Equal(ICloudStatus.Ok, Row.Status);
        Assert.Single(_dav.Cards);
        Assert.Empty(_apns.Notices);
    }

    [Fact]
    public async Task ANoticeThatDidNotGoOut_IsSentAgainOnTheNextLookUp()
    {
        _dav.Fail = _ => HttpStatusCode.Unauthorized;
        _apns.Result = new PushResult(false, "BadDeviceToken", false, 400);
        await UnauthorizeAsync();
        Assert.Equal(ICloudStatus.Unauthorized, Row.Status);
        Assert.Null(Row.NoticeSentAt);
        Assert.Single(_apns.Notices);

        _apns.Result = new PushResult(true, "200", false, 200);
        _time.Advance(ICloudWriter.AccountRecheck);
        await RunAsync();
        Assert.Equal(2, _apns.Notices.Count);
        Assert.NotNull(Row.NoticeSentAt);

        _time.Advance(ICloudWriter.AccountRecheck);
        await RunAsync();
        Assert.Equal(2, _apns.Notices.Count);
        Assert.Equal(ICloudWriter.UnauthorizedBody, _apns.Notices[0].Body);
    }

    private static ClientSettings Named(JsonObject names, bool iob = false) => ClientSettings.FromJson(new JsonObject
    {
        ["contactNames"] = names,
        ["contactIOB"] = iob ? "Separate" : "Off",
    });

    /// The job for the current reading, its images stale.
    private ContactJob StaleJob(ClientSettings? settings = null)
    {
        var s = settings ?? Settings();
        return new ContactJob(_device, _apnsConfig,
            WatchText.Cards(new WatchReading(_readingAt, _sgv, 2, "Flat", 1.5), s, s.Contact, Now, TimeSpan.Zero), _readingAt);
    }

    private static string StalePhoto(string time) =>
        "PHOTO;ENCODING=b;TYPE=PNG:" + Convert.ToBase64String(ContactImageRenderer.Shared.Png(new ContactFrame("", [], 0, 0, 0, time, true)));

    // MARK: Card errors

    [Fact]
    public async Task ACardICloudRefuses_BacksOffThatCardAlone_AndItsStaleImageStillGoesOut()
    {
        _dav.Add("BG.vcf", FakeCardDav.LoopFollowCard("BG", BgName));
        _dav.Add("IOB.vcf", FakeCardDav.LoopFollowCard("IOB", IobName));
        var settings = Settings(iob: true);
        _dav.Fail = r => r.Method == HttpMethod.Put && r.RequestUri!.AbsolutePath.EndsWith("/BG.vcf", StringComparison.Ordinal)
            ? HttpStatusCode.Forbidden
            : null;

        await RunAsync(Job(settings));

        Assert.Equal(ICloudStatus.Ok, Row.Status);
        Assert.Equal(ICloudCardStates.Error, Row.Cards["BG"].State);
        Assert.Equal(2, _dav.Cards["IOB.vcf"].Version);

        // Within the card's backoff only a stale image is written to it.
        _dav.Fail = null;
        _time.Advance(TimeSpan.FromSeconds(30));
        _dav.Requests.Clear();
        await RunAsync(Job(settings));
        Assert.DoesNotContain(_dav.Requests, r => r.Path.EndsWith("/BG.vcf", StringComparison.Ordinal));

        await RunAsync(StaleJob(settings));
        Assert.Equal(StalePhoto(Job(settings).Cards[0].Frame.Time), PhotoOf(CardText("BG.vcf")));
        Assert.Equal(ICloudCardStates.Ok, Row.Cards["BG"].State);
    }

    [Fact]
    public async Task AWriteLateForItsReading_DoesNotHoldBackTheNextReading()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        _time.Advance(TimeSpan.FromMinutes(3));
        await RunAsync();

        _time.Advance(TimeSpan.FromMinutes(2));
        _readingAt = Now;
        _sgv = 140;
        _dav.Requests.Clear();
        await RunAsync();

        Assert.Single(_dav.Requests, r => r.Method == "PUT");
    }

    [Fact]
    public async Task ANameThatIsNotACardName_IsRecordedAsNoName()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));

        await RunAsync(Job(Named(new JsonObject { ["BG"] = BgName, ["IOB"] = "LoopFollow IOB" }, iob: true)));

        Assert.Equal(ICloudCardStates.NoName, Row.Cards["IOB"].State);
        Assert.Equal(ICloudCardStates.Ok, Row.Cards["BG"].State);
        Assert.Single(_dav.Cards);
    }

    // MARK: Names

    [Fact]
    public async Task AKnownCardTheUserRenamed_IsNotWrittenAgain()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        await RunAsync();
        var card = _dav.Cards["APP-UID.vcf"];
        card.Text = card.Text.Replace($"N:;{BgName};;;", "N:Doe;Jane;;;").Replace($"FN:{BgName}", "FN:Jane Doe");
        card.Version++;
        var renamed = card.Text;

        NextReading(140);
        await RunAsync();

        Assert.Equal(renamed, CardText("APP-UID.vcf"));
        Assert.NotEqual(FakeCardDav.Book + "APP-UID.vcf", Row.Refs["BG"].Href);
    }

    [Fact]
    public async Task ANewCardName_LeavesTheOldCardStale_AndWritesTheNewName()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        _dav.Add("KID.vcf", FakeCardDav.LoopFollowCard("KID", "Kid - BG"));
        await RunAsync();

        NextReading(140);
        var renamed = Named(new JsonObject { ["BG"] = "Kid - BG" });
        await RunAsync(Job(renamed));

        Assert.Equal(StalePhoto(Job(renamed).Cards[0].Frame.Time), PhotoOf(CardText("APP-UID.vcf")));
        Assert.Equal(2, _dav.Cards["KID.vcf"].Version);
        Assert.Equal(new ICloudCardRef(FakeCardDav.Book + "KID.vcf", "KID", "Kid - BG"), Row.Refs["BG"]);
    }

    // MARK: Duplicates that stay

    [Fact]
    public async Task DuplicatesICloudWillNotRemove_AreNotSearchedForOnEveryWrite()
    {
        Duplicates(3);
        _dav.Fail = r => r.Method == HttpMethod.Delete ? HttpStatusCode.PreconditionFailed : null;
        await RunAsync();
        Assert.True(Row.Cards["BG"].CleanupPending);
        Assert.Equal(3, _dav.Cards.Count);

        NextReading(140);
        _dav.Requests.Clear();
        await RunAsync();
        Assert.Equal(["PUT"], _dav.Requests.Select(r => r.Method));

        _time.Advance(ICloudWriter.HoldRecheck);
        _readingAt = Now;
        _sgv = 150;
        _dav.Requests.Clear();
        await RunAsync();
        Assert.True(_dav.Count("REPORT") > 0);
    }

    // MARK: Cards no job asks for

    [Fact]
    public async Task ACardNoJobAsksFor_GetsTheStaleImage_UnlessSomeoneWroteItSince()
    {
        _dav.Add("BG.vcf", FakeCardDav.LoopFollowCard("BG", BgName));
        _dav.Add("IOB.vcf", FakeCardDav.LoopFollowCard("IOB", IobName));
        await RunAsync(Job(Settings(iob: true)));
        var time = Job().Cards[0].Frame.Time;
        // The app writes the IOB card itself.
        _dav.Cards["IOB.vcf"].Text = FakeCardDav.LoopFollowCard("IOB", IobName);
        _dav.Cards["IOB.vcf"].Version++;
        var app = CardText("IOB.vcf");

        _time.Advance(ICloudWriter.IdleStale - TimeSpan.FromMinutes(1));
        await _writer.SweepAsync(CancellationToken.None);
        Assert.NotEqual(StalePhoto(time), PhotoOf(CardText("BG.vcf")));

        _time.Advance(TimeSpan.FromMinutes(1));
        await _writer.SweepAsync(CancellationToken.None);

        Assert.Equal(StalePhoto(time), PhotoOf(CardText("BG.vcf")));
        Assert.Equal(app, CardText("IOB.vcf"));

        _dav.Requests.Clear();
        await _writer.SweepAsync(CancellationToken.None);
        Assert.Empty(_dav.Requests);
    }

    [Fact]
    public async Task ACardNoJobAsksFor_WrittenWithoutAnETag_IsReadAndGetsTheStaleImage()
    {
        _dav.PutReturnsETag = false;
        _dav.Add("BG.vcf", FakeCardDav.LoopFollowCard("BG", BgName));
        _dav.Add("IOB.vcf", FakeCardDav.LoopFollowCard("IOB", IobName));
        await RunAsync(Job(Settings(iob: true)));
        var time = Job().Cards[0].Frame.Time;
        // The app writes the IOB card itself.
        _dav.Cards["IOB.vcf"].Text = FakeCardDav.LoopFollowCard("IOB", IobName);
        _dav.Cards["IOB.vcf"].Version++;
        var app = CardText("IOB.vcf");

        _time.Advance(ICloudWriter.IdleStale);
        await _writer.SweepAsync(CancellationToken.None);

        Assert.Equal(StalePhoto(time), PhotoOf(CardText("BG.vcf")));
        Assert.Equal(app, CardText("IOB.vcf"));
    }

    [Fact]
    public async Task TheSweep_BacksOffWhenICloudFails()
    {
        _dav.Add("BG.vcf", FakeCardDav.LoopFollowCard("BG", BgName));
        await RunAsync();
        _time.Advance(ICloudWriter.IdleStale);
        _dav.Fail = _ => HttpStatusCode.ServiceUnavailable;
        _dav.Requests.Clear();

        await _writer.SweepAsync(CancellationToken.None);
        Assert.Single(_dav.Requests, r => r.Method == "PUT" && r.Path.EndsWith("/BG.vcf", StringComparison.Ordinal));
        _dav.Requests.Clear();
        _time.Advance(ICloudWriter.SweepEvery);
        await _writer.SweepAsync(CancellationToken.None);
        Assert.Empty(_dav.Requests);

        _dav.Fail = null;
        _time.Advance(ICloudWriter.Backoff[0]);
        await _writer.SweepAsync(CancellationToken.None);
        Assert.Equal(StalePhoto(Job().Cards[0].Frame.Time), PhotoOf(CardText("BG.vcf")));
    }

    // MARK: Removal while a write runs

    [Fact]
    public async Task RemovingTheCredentials_CancelsTheWriteThatRuns_SoNoValueLandsAfterTheStaleImage()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        await RunAsync();
        var hung = 0;
        _dav.HangOn = r => r.Method == HttpMethod.Put && Interlocked.Increment(ref hung) == 1;
        NextReading(140);
        _writer.Submit(Job());
        var writing = _writer.ProcessPendingAsync(CancellationToken.None);
        while (Volatile.Read(ref hung) == 0) await Task.Delay(10, TestContext.Current.CancellationToken);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var removed = await _writer.WriteStaleThenAsync(_device, TimeSpan.FromSeconds(10),
            () => Task.FromResult(_store.ICloud.Remove(_device)));
        await writing.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(removed);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"the removal took {clock.Elapsed}");
        Assert.Equal(StalePhoto(Job().Cards[0].Frame.Time), PhotoOf(CardText("APP-UID.vcf")));
    }

    [Fact]
    public async Task StaleImages_AreWrittenInParallel()
    {
        _dav.Add("BG.vcf", FakeCardDav.LoopFollowCard("BG", BgName));
        _dav.Add("IOB.vcf", FakeCardDav.LoopFollowCard("IOB", IobName));
        await RunAsync(Job(Settings(iob: true)));
        _dav.Delay = TimeSpan.FromMilliseconds(100);

        await _writer.WriteStaleThenAsync(_device, ICloudWriter.StaleWriteLimit, () => Task.FromResult(_store.ICloud.Remove(_device)));

        Assert.Equal(2, _dav.MostAtOnce);
        Assert.Equal(StalePhoto(Job().Cards[0].Frame.Time), PhotoOf(CardText("IOB.vcf")));
    }

    [Fact]
    public async Task AListingWhoseBodyStalls_EndsTheWrite_AndBacksOff()
    {
        _dav.StallBodyAfter = 200;
        var writer = new ICloudWriter(_store, new ICloudDavClient(_dav) { ListingTimeLimit = TimeSpan.FromMilliseconds(100) }, _apns, _logs, _time);

        writer.Submit(Job());
        await writer.ProcessPendingAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(ICloudStatus.Unreachable, Row.Status);
        Assert.Equal(1, _dav.StalledBodiesDisposed);
    }

    [Fact]
    public async Task TheWorker_WritesTheCardsNoJobAsksFor_OnItsOwn()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        using var stop = new CancellationTokenSource();
        var worker = _writer.RunAsync(stop.Token);
        _writer.Submit(Job());
        while (_dav.Cards["APP-UID.vcf"].Version < 2) await Task.Delay(10, TestContext.Current.CancellationToken);

        for (var i = 0; i < 100 && PhotoOf(CardText("APP-UID.vcf")) != StalePhoto(Job().Cards[0].Frame.Time); i++)
        {
            _time.Advance(ICloudWriter.SweepEvery);
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.Equal(StalePhoto(Job().Cards[0].Frame.Time), PhotoOf(CardText("APP-UID.vcf")));
        await stop.CancelAsync();
        await worker.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    // MARK: The worker

    [Fact]
    public async Task ANewerJob_ReplacesTheOneWaiting()
    {
        _writer.Submit(Job());
        NextReading(200);
        _writer.Submit(Job());
        await _writer.ProcessPendingAsync(CancellationToken.None);

        Assert.Single(_dav.Requests, r => r.Method == "PUT");
        Assert.Equal(1, Row.Saves);
    }

    [Fact]
    public async Task RemovingTheCredentials_WritesStaleImagesFirst_AndNothingAfter()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        await RunAsync();
        var fresh = PhotoOf(CardText("APP-UID.vcf"));

        var removed = await _writer.WriteStaleThenAsync(_device, TimeSpan.FromSeconds(5), () => Task.FromResult(_store.ICloud.Remove(_device)));

        Assert.True(removed);
        var stale = PhotoOf(CardText("APP-UID.vcf"));
        Assert.NotEqual(fresh, stale);
        var expected = ContactImageRenderer.Shared.Png(new ContactFrame("", [], 0, 0, 0, Job().Cards[0].Frame.Time, true));
        Assert.Equal("PHOTO;ENCODING=b;TYPE=PNG:" + Convert.ToBase64String(expected), stale);

        _dav.Requests.Clear();
        NextReading(130);
        await RunAsync();
        Assert.Empty(_dav.Requests);
    }

    [Fact]
    public async Task RemovingTheCredentials_GoesOnWhenICloudHangs()
    {
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));
        await RunAsync();
        _dav.Hang = new TaskCompletionSource();

        var removed = await _writer.WriteStaleThenAsync(_device, TimeSpan.FromMilliseconds(100),
            () => Task.FromResult(_store.ICloud.Remove(_device)));

        Assert.True(removed);
        Assert.False(_store.ICloud.ContainsKey(_device));
    }

    [Fact]
    public async Task AListingWithoutTheNameFields_IsAskedAgainForWholeCards()
    {
        _dav.CardDataOnlyWhole = true;
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));

        await RunAsync();

        Assert.Equal(["REPORT", "REPORT", "GET", "PUT"], _dav.Requests.Select(r => r.Method));
        Assert.Single(_dav.Cards);
        Assert.Equal("APP-UID", Row.Refs["BG"].Uid);
    }

    [Fact]
    public async Task AListingWithoutCards_MakesNoCard()
    {
        _dav.NeverCardData = true;
        _dav.Add("APP-UID.vcf", FakeCardDav.LoopFollowCard("APP-UID", BgName));

        await RunAsync();

        Assert.Equal(["REPORT", "REPORT"], _dav.Requests.Select(r => r.Method));
        Assert.Single(_dav.Cards);
        Assert.Equal(ICloudStatus.Unreachable, Row.Status);
    }

    [Fact]
    public async Task SeveralTypesToFind_AreFoundInOneSearch()
    {
        await RunAsync(Job(Settings(iob: true)));

        Assert.Equal(1, _dav.Count("REPORT"));
        Assert.Equal(2, _dav.Cards.Count);
        Assert.Equal([BgName, IobName], _dav.Cards.Values.Select(c => VCard.GivenName(c.Text)).Order());
    }

    [Fact]
    public async Task ARemovalCutOffByTheTimeLimit_IsTakenUpAgainNextTime()
    {
        var writer = new ICloudWriter(_store, new ICloudDavClient(_dav), _apns, _logs, _time)
        {
            RemovalSpacing = TimeSpan.Zero,
            WriteBudgetLimit = TimeSpan.FromMilliseconds(200),
        };
        Duplicates(3);
        _dav.HangOn = r => r.Method == HttpMethod.Delete;
        writer.Submit(Job());
        await writer.ProcessPendingAsync(CancellationToken.None);

        Assert.Equal(3, _dav.Cards.Count);
        Assert.True(Row.Cards["BG"].CleanupPending);
        Assert.Equal("DUP-2", Row.Refs["BG"].Uid);

        _dav.HangOn = null;
        _dav.Requests.Clear();
        _time.Advance(TimeSpan.FromMinutes(1));
        NextReading(130);
        writer.Submit(Job());
        await writer.ProcessPendingAsync(CancellationToken.None);
        Assert.Equal("REPORT", _dav.Requests[0].Method);
        Assert.Single(_dav.Cards);
        Assert.False(Row.Cards["BG"].CleanupPending);
    }

    [Fact]
    public async Task AContactBeyondTheFirstRemovals_IsSeenBeforeAnythingIsWrittenOrRemoved()
    {
        var count = ICloudWriter.RemovalsPerWrite + 5;
        Duplicates(count, i => i == count - 3
            ? FakeCardDav.LoopFollowCard("PHONE", BgName).Replace("END:VCARD", "TEL:+46700000000\r\nEND:VCARD")
            : FakeCardDav.LoopFollowCard($"DUP-{i}", BgName));
        var before = _dav.Cards.ToDictionary(c => c.Key, c => c.Value.Text);

        await RunAsync();

        Assert.Equal(ICloudCardStates.Ambiguous, Row.Cards["BG"].State);
        Assert.Empty(Row.Refs);
        Assert.Equal(before, _dav.Cards.ToDictionary(c => c.Key, c => c.Value.Text));
        Assert.DoesNotContain(_dav.Requests, r => r.Method is "PUT" or "DELETE");
    }

    [Fact]
    public async Task AFreshValueAfterAStaleOne_IsWrittenAtOnce()
    {
        await RunAsync();
        _time.Advance(TimeSpan.FromMinutes(12));
        await RunAsync();
        _dav.Requests.Clear();

        _time.Advance(TimeSpan.FromMinutes(1));
        _readingAt = Now;
        _sgv = 140;
        await RunAsync();

        Assert.Single(_dav.Requests, r => r.Method == "PUT");
    }
}
