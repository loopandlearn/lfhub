using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using LFHub.Api;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine;
using LFHub.ICloud;
using LFHub.Tests.Db;
using LFHub.Tests.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace LFHub.Tests.Api;

/// The iCloud endpoints on a test server, over the real store (see PostgresFixture), a fake
/// iCloud and the hub's own log buffer, so what the log carries is what a device reads.
public sealed class ICloudApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string SetupToken = "setup-token-for-tests";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero));
    private readonly FakeICloud _icloud = new();
    private readonly FakeCardDav _cards = new();
    private readonly HubLogBuffer _log = new();
    private WebApplication? _app;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _ = db.DataSource;
        var store = db.Store;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(_log);
        builder.Services.AddHubJson();
        builder.Services.AddSingleton<TimeProvider>(_time);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<IHubStore>(store);
        builder.Services.AddSingleton(_log);
        builder.Services.AddSingleton<IApnsClient>(new FakeApns());
        builder.Services.AddSingleton(new ICloudDavClient(_icloud) { RequestTimeLimit = TimeSpan.FromMilliseconds(300) });
        builder.Services.AddSingleton(sp => new ICloudWriter(sp.GetRequiredService<IHubStore>(),
            new ICloudDavClient(new CardRouter(_icloud, _cards)), sp.GetRequiredService<IApnsClient>(),
            sp.GetRequiredService<ILoggerFactory>(), _time));
        builder.Services.AddSingleton<HubEngine>();
        _app = builder.Build();
        HubApi.Map(_app, SetupToken);
        await _app.StartAsync(Ct);
        _client = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        _cards.Dispose();
    }

    /// Card requests go to the address book, the rest to discovery.
    private sealed class CardRouter(FakeICloud discovery, FakeCardDav cards) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var invoker = new HttpMessageInvoker(
                request.RequestUri!.AbsolutePath.StartsWith(FakeCardDav.Book.AbsolutePath, StringComparison.Ordinal) ? cards : discovery,
                disposeHandler: false);
            return invoker.SendAsync(request, ct);
        }
    }

    private static readonly object Valid = new { appleId = FakeICloud.AppleId, appPassword = FakeICloud.Password };

    private async Task<JsonObject> ClaimAsync(object? extra = null)
    {
        var response = await _client.PostAsJsonAsync("/v1/claim", extra ?? new { setupToken = SetupToken, deviceName = "Phone" }, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!;
    }

    private async Task<(Guid Id, string Key)> DeviceAsync()
    {
        var claim = await ClaimAsync();
        // Claims are limited to five a minute across the hub.
        _time.Advance(TimeSpan.FromSeconds(13));
        return (claim["deviceId"]!.GetValue<Guid>(), claim["deviceKey"]!.GetValue<string>());
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? key, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body is string raw) request.Content = new StringContent(raw, Encoding.UTF8, "application/json");
        else if (body is not null) request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request, Ct);
    }

    private async Task<JsonObject> StatusAsync(string key)
    {
        var response = await SendAsync(HttpMethod.Get, "/v1/device/icloud", key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!;
    }

    private async Task<JsonNode> MeICloudAsync(string key)
    {
        var me = await (await SendAsync(HttpMethod.Get, "/v1/me", key)).Content.ReadFromJsonAsync<JsonObject>(Ct);
        return me!["device"]!.AsObject()["icloud"]!;
    }

    private async Task<string> HubLogAsync(string key) =>
        await (await SendAsync(HttpMethod.Get, "/v1/device/log", key)).Content.ReadAsStringAsync(Ct);

    [Fact]
    public async Task Put_StoresTheCredentialsSealedAndAnswersTheStatus()
    {
        var (id, key) = await DeviceAsync();
        var response = await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        var status = JsonNode.Parse(body)!.AsObject();
        Assert.True(status["configured"]!.GetValue<bool>());
        Assert.Equal("pending", status["status"]!.GetValue<string>());
        Assert.NotNull(status["statusAt"]);
        Assert.Null(status["lastWriteOkAt"]);
        Assert.Null(status["failingSince"]);
        Assert.Empty(status["contact"]!["cards"]!.AsArray());
        Assert.Equal("off", status["calendar"]!["state"]!.GetValue<string>());
        AssertCarriesNoAccount(body);

        var get = await StatusAsync(key);
        Assert.Equal(body, get.ToJsonString());

        var me = await (await SendAsync(HttpMethod.Get, "/v1/me", key)).Content.ReadAsStringAsync(Ct);
        Assert.Contains("\"icloud\":{\"configured\":true,\"status\":\"pending\",\"lastWriteOkAt\":null}", me, StringComparison.Ordinal);
        AssertCarriesNoAccount(me);

        var sealedCredentials = await db.ScalarAsync<string>(
            "SELECT credentials_sealed FROM lfhub.device_icloud WHERE device_id = @id", ("id", id));
        var sealedEndpoints = await db.ScalarAsync<string>(
            "SELECT endpoints_sealed FROM lfhub.device_icloud WHERE device_id = @id", ("id", id));
        AssertCarriesNoAccount(sealedCredentials!);
        AssertCarriesNoAccount(sealedEndpoints!);

        var account = await db.Store.ICloudAccountAsync(id);
        Assert.Equal(FakeICloud.AppleId, account!.Credentials.AppleId);
        Assert.Equal(FakeICloud.Password, account.Credentials.AppPassword);
        Assert.Equal($"https://{FakeICloud.ContactsHost}/{FakeICloud.AccountId}/carddavhome/card/",
            account.Endpoints!.AddressBook.AbsoluteUri);
    }

    [Fact]
    public async Task Get_WithoutCredentialsIsNotConfigured()
    {
        var (_, key) = await DeviceAsync();
        var status = await StatusAsync(key);
        Assert.False(status["configured"]!.GetValue<bool>());
        Assert.Null(status["status"]);
        Assert.Null(status["contact"]);
        Assert.False((await MeICloudAsync(key))["configured"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Endpoints_NeedTheDeviceKey()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", null, Valid)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/v1/device/icloud", "lfh_unknown")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Delete, "/v1/device/icloud", "lfh_unknown")).StatusCode);
        Assert.Empty(_icloud.Requests);
    }

    [Fact]
    public async Task Put_AppleRefusingTheCredentialsIsA422AndNothingIsStored()
    {
        var (_, key) = await DeviceAsync();
        _icloud.AcceptedPassword = "zzzz-zzzz-zzzz-zzzz";
        var response = await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        var problem = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Apple did not accept the Apple ID or app-specific password", problem, StringComparison.Ordinal);
        AssertCarriesNoAccount(problem);
        Assert.False((await StatusAsync(key))["configured"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Put_ARefusedPasswordLeavesTheStoredCredentialsAsTheyWere()
    {
        var (id, key) = await DeviceAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid)).StatusCode);
        var response = await SendAsync(HttpMethod.Put, "/v1/device/icloud", key,
            new { appleId = FakeICloud.AppleId, appPassword = "wxyzwxyzwxyzwxyz" });
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        Assert.Equal(FakeICloud.Password, (await db.Store.ICloudAccountAsync(id))!.Credentials.AppPassword);
    }

    [Theory]
    [InlineData("unreachable")]
    [InlineData("redirect")]
    [InlineData("hang")]
    public async Task Put_ICloudFailingOrRedirectingElsewhereIsA502AndNothingIsStored(string failure)
    {
        var (_, key) = await DeviceAsync();
        switch (failure)
        {
            case "unreachable": _icloud.AnswerAll = HttpStatusCode.ServiceUnavailable; break;
            case "redirect": _icloud.RootRedirect = (HttpStatusCode.TemporaryRedirect, "https://collector.example.org/"); break;
            case "hang": _icloud.Hang = true; break;
        }
        var response = await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.False((await StatusAsync(key))["configured"]!.GetValue<bool>());
        Assert.All(_icloud.Requests, r => Assert.EndsWith(".icloud.com", r.Uri.Host, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("", FakeICloud.Password)]
    [InlineData("no-at-sign", FakeICloud.Password)]
    [InlineData("a:b@example.org", FakeICloud.Password)]
    [InlineData("two@at@example.org", FakeICloud.Password)]
    [InlineData("with space@example.org", FakeICloud.Password)]
    [InlineData(FakeICloud.AppleId, "")]
    [InlineData(FakeICloud.AppleId, "short")]
    [InlineData(FakeICloud.AppleId, "abcd-efgh-ijkl-mnop-qrst")]
    [InlineData(FakeICloud.AppleId, "abcd efgh ijkl mnop")]
    [InlineData(FakeICloud.AppleId, "abcd-efgh-ijkl-mno1")]
    [InlineData(FakeICloud.AppleId, "my normal password")]
    public async Task Put_ValidatesBeforeAnythingGoesToApple(string appleId, string appPassword)
    {
        var (_, key) = await DeviceAsync();
        var response = await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, new { appleId, appPassword });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadAsStringAsync(Ct);
        if (appPassword.Length > 0) Assert.DoesNotContain(appPassword, problem, StringComparison.Ordinal);
        if (appleId.Length > 0) Assert.DoesNotContain(appleId, problem, StringComparison.Ordinal);
        Assert.Empty(_icloud.Requests);
    }

    [Fact]
    public async Task Put_AcceptsALongAppleIdUpToTheLimitAndAPasswordWithoutDashes()
    {
        var (_, key) = await DeviceAsync();
        var longest = new string('a', 242) + "@example.org";
        Assert.Equal(254, longest.Length);
        Assert.Equal((HttpStatusCode)422,
            (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, new { appleId = longest, appPassword = FakeICloud.Password })).StatusCode);
        Assert.Single(_icloud.Requests);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, new { appleId = "a" + longest, appPassword = FakeICloud.Password })).StatusCode);
        Assert.Single(_icloud.Requests);
        _icloud.AcceptedPassword = "abcdefghijklmnop";
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key,
            new { appleId = $" {FakeICloud.AppleId} ", appPassword = "abcdefghijklmnop" })).StatusCode);
    }

    [Fact]
    public async Task Put_IsLimitedToFiveAttemptsPerDeviceInTenMinutes()
    {
        var (_, key) = await DeviceAsync();
        var (_, other) = await DeviceAsync();
        _icloud.AcceptedPassword = "zzzz-zzzz-zzzz-zzzz";
        for (var i = 0; i < 5; i++)
            Assert.Equal((HttpStatusCode)422, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid)).StatusCode);
        var limited = await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("600", limited.Headers.RetryAfter?.ToString());
        Assert.Equal(5, _icloud.Requests.Count);

        Assert.Equal((HttpStatusCode)422, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", other, Valid)).StatusCode);

        _time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        _icloud.AcceptedPassword = FakeICloud.Password;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid)).StatusCode);
    }

    [Fact]
    public async Task Put_IsLimitedToTwentyAttemptsAnHourAcrossTheHub()
    {
        _icloud.AcceptedPassword = "zzzz-zzzz-zzzz-zzzz";
        var keys = new List<string>();
        for (var i = 0; i < 5; i++) keys.Add((await DeviceAsync()).Key);

        // A device held back by its own limit does not use up the hub's.
        for (var i = 0; i < 6; i++) await SendAsync(HttpMethod.Put, "/v1/device/icloud", keys[0], Valid);
        Assert.Equal(5, _icloud.Requests.Count);

        for (var i = 0; i < 15; i++)
            Assert.Equal((HttpStatusCode)422, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", keys[1 + i / 5], Valid)).StatusCode);
        Assert.Equal(20, _icloud.Requests.Count);

        var limited = await SendAsync(HttpMethod.Put, "/v1/device/icloud", keys[4], Valid);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("3600", limited.Headers.RetryAfter?.ToString());
        Assert.Equal(20, _icloud.Requests.Count);

        // The refused attempt did not count against the device: after the hour it has five again.
        _time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        for (var i = 0; i < 5; i++)
            Assert.Equal((HttpStatusCode)422, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", keys[4], Valid)).StatusCode);
    }

    [Fact]
    public async Task Put_ADeviceRemovedWhileICloudAnswersIsUnknown()
    {
        var (id, key) = await DeviceAsync();
        _icloud.OnRequest = () => db.ExecuteAsync("DELETE FROM lfhub.devices WHERE id = @id", ("id", id));
        var response = await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM lfhub.device_icloud WHERE device_id = @id", ("id", id)));
    }

    [Fact]
    public async Task CredentialsThatDoNotOpen_ShowAsNeedsPassword()
    {
        var (id, key) = await DeviceAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid)).StatusCode);
        var otherKey = new SecretBox(Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        await db.ExecuteAsync("UPDATE lfhub.device_icloud SET credentials_sealed = @c WHERE device_id = @id",
            ("c", otherKey.Seal("{}")), ("id", id));

        var status = await StatusAsync(key);
        Assert.True(status["configured"]!.GetValue<bool>());
        Assert.Equal("needsPassword", status["status"]!.GetValue<string>());
        Assert.Equal("needsPassword", (await MeICloudAsync(key))["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Me_AnswersWhenTheICloudStateCannotBeRead()
    {
        var (_, key) = await DeviceAsync();
        await db.ExecuteAsync("ALTER TABLE lfhub.device_icloud RENAME TO device_icloud_away");
        try
        {
            var response = await SendAsync(HttpMethod.Get, "/v1/me", key);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var me = await response.Content.ReadFromJsonAsync<JsonObject>(Ct);
            Assert.Null(me!["device"]!["icloud"]);
            Assert.Contains("iCloud state for", await HubLogAsync(key), StringComparison.Ordinal);
        }
        finally
        {
            await db.ExecuteAsync("ALTER TABLE lfhub.device_icloud_away RENAME TO device_icloud");
        }
    }

    [Fact]
    public async Task Delete_RemovesTheCredentialsAndIsIdempotent()
    {
        var (id, key) = await DeviceAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/v1/device/icloud", key)).StatusCode);
        Assert.False((await StatusAsync(key))["configured"]!.GetValue<bool>());
        Assert.Null(await db.Store.ICloudAccountAsync(id));
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/v1/device/icloud", key)).StatusCode);
    }

    [Fact]
    public async Task MemberDevice_SetsItsOwnAccount()
    {
        var (_, adminKey) = await DeviceAsync();
        var code = (await (await SendAsync(HttpMethod.Post, "/v1/invites", adminKey)).Content.ReadFromJsonAsync<JsonObject>(Ct))!["code"]!
            .GetValue<string>();
        var join = await (await _client.PostAsJsonAsync("/v1/join", new { code, deviceName = "Grandma" }, Ct))
            .Content.ReadFromJsonAsync<JsonObject>(Ct);
        var memberKey = join!["deviceKey"]!.GetValue<string>();

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", memberKey, Valid)).StatusCode);
        Assert.True((await StatusAsync(memberKey))["configured"]!.GetValue<bool>());
        Assert.False((await StatusAsync(adminKey))["configured"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ReplacedDevice_KeepsTheCredentials()
    {
        var (id, key) = await DeviceAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid)).StatusCode);

        var claim = await ClaimAsync(new { setupToken = SetupToken, deviceName = "New phone", replace = id });
        var newKey = claim["deviceKey"]!.GetValue<string>();
        Assert.Equal(id, claim["deviceId"]!.GetValue<Guid>());

        Assert.True((await StatusAsync(newKey))["configured"]!.GetValue<bool>());
        Assert.True((await MeICloudAsync(newKey))["configured"]!.GetValue<bool>());
        Assert.Equal(FakeICloud.AppleId, (await db.Store.ICloudAccountAsync(id))!.Credentials.AppleId);
    }

    [Fact]
    public async Task CopiedDevice_DoesNotGetTheCredentials()
    {
        var (id, key) = await DeviceAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid)).StatusCode);

        var claim = await ClaimAsync(new { setupToken = SetupToken, deviceName = "Second phone", copyFrom = id });
        var copyKey = claim["deviceKey"]!.GetValue<string>();

        Assert.False((await StatusAsync(copyKey))["configured"]!.GetValue<bool>());
        Assert.False((await MeICloudAsync(copyKey))["configured"]!.GetValue<bool>());
        Assert.Null(await db.Store.ICloudAccountAsync(claim["deviceId"]!.GetValue<Guid>()));
        Assert.True((await StatusAsync(key))["configured"]!.GetValue<bool>());
    }

    [Fact]
    public async Task DeviceLeaving_TakesTheCredentialsWithIt()
    {
        var (id, key) = await DeviceAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/v1/device", key)).StatusCode);
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM lfhub.device_icloud WHERE device_id = @id", ("id", id)));
    }

    [Fact]
    public async Task Log_CarriesNoAppleIdPasswordOrICloudAddressOnAnyPath()
    {
        var (_, key) = await DeviceAsync();

        _icloud.AcceptedPassword = "zzzz-zzzz-zzzz-zzzz";
        await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        _icloud.AcceptedPassword = FakeICloud.Password;
        _icloud.RootRedirect = (HttpStatusCode.MovedPermanently, "https://collector.example.org/" + FakeICloud.AppleId);
        await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        _icloud.RootRedirect = null;
        _icloud.HomeHref = $"https://collector.example.org/{FakeICloud.AccountId}/";
        await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        _icloud.HomeHref = null;
        _icloud.AnswerAll = HttpStatusCode.ServiceUnavailable;
        await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        _icloud.AnswerAll = null;
        await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, "{\"appleId\": 5, \"appPassword\": \"" + FakeICloud.Password + "\"}");
        _time.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid)).StatusCode);
        await StatusAsync(key);
        await SendAsync(HttpMethod.Get, "/v1/me", key);
        await SendAsync(HttpMethod.Delete, "/v1/device/icloud", key);

        var log = await HubLogAsync(key);
        Assert.Contains("iCloud credentials set for", log, StringComparison.Ordinal);
        Assert.Contains("not accepted by Apple", log, StringComparison.Ordinal);
        Assert.Contains("iCloud answered 503", log, StringComparison.Ordinal);
        Assert.Contains("iCloud credentials removed for", log, StringComparison.Ordinal);
        AssertCarriesNoAccount(log);
        Assert.DoesNotContain("collector", log, StringComparison.Ordinal);
    }

    /// Neither the Apple ID nor the password (as entered or without dashes), the Basic credential,
    /// nor anything of the account's iCloud addresses.
    private static void AssertCarriesNoAccount(string text)
    {
        Assert.DoesNotContain(FakeICloud.AppleId, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("parent", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(FakeICloud.Password, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(FakeICloud.Password.Replace("-", "", StringComparison.Ordinal), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(FakeICloud.Basic(FakeICloud.AppleId, FakeICloud.Password)["Basic ".Length..], text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeICloud.AccountId, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeICloud.ContactsHost, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("icloud.com", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Delete_WritesAStaleImageToTheKnownCards_BeforeTheCredentialsGo()
    {
        var (deviceId, key) = await DeviceAsync();
        await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        var account = await db.Store.ICloudAccountAsync(deviceId);
        _cards.Add("A.vcf", FakeCardDav.LoopFollowCard("A", "LoopFollow - BG"));
        await db.Store.SaveICloudContactAsync(deviceId, account!.Generation, ICloudStatus.Ok, true,
            new Dictionary<string, ICloudCardState> { ["BG"] = new(ICloudCardStates.Ok, 1, 0) },
            new Dictionary<string, ICloudCardRef> { ["BG"] = new(new Uri(FakeCardDav.Book, "A.vcf").AbsoluteUri, "A") });

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/v1/device/icloud", key)).StatusCode);

        var stale = ContactImageRenderer.Shared.Png(new ContactFrame("", [], 0, 0, 0, "", true));
        Assert.Contains("PHOTO;ENCODING=b;TYPE=PNG:" + Convert.ToBase64String(stale), VCard.Unfold(_cards.Cards["A.vcf"].Text));
        Assert.Null(await db.Store.ICloudAccountAsync(deviceId));
        Assert.Equal(["GET", "PUT"], _cards.Requests.Select(r => r.Method));
    }

    private async Task<Guid> WithKnownCardAsync(Guid deviceId)
    {
        var account = await db.Store.ICloudAccountAsync(deviceId);
        _cards.Add("A.vcf", FakeCardDav.LoopFollowCard("A", "LoopFollow - BG"));
        await db.Store.SaveICloudContactAsync(deviceId, account!.Generation, ICloudStatus.Ok, true,
            new Dictionary<string, ICloudCardState> { ["BG"] = new(ICloudCardStates.Ok, 1, 0) },
            new Dictionary<string, ICloudCardRef> { ["BG"] = new(new Uri(FakeCardDav.Book, "A.vcf").AbsoluteUri, "A", "LoopFollow - BG") });
        return deviceId;
    }

    private bool CardIsStale() =>
        VCard.Unfold(_cards.Cards["A.vcf"].Text).Contains(
            "PHOTO;ENCODING=b;TYPE=PNG:" + Convert.ToBase64String(ContactImageRenderer.Shared.Png(new ContactFrame("", [], 0, 0, 0, "", true))));

    [Fact]
    public async Task AnotherAppleId_LeavesTheOldAccountsCardsStale_WithTheOldCredentials()
    {
        var (deviceId, key) = await DeviceAsync();
        await db.Store.SetICloudAsync(deviceId, new ICloudCredentials("other@example.org", FakeICloud.Password),
            new ICloudEndpoints(FakeCardDav.Book));
        await WithKnownCardAsync(deviceId);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid)).StatusCode);

        Assert.True(CardIsStale());
        Assert.All(_cards.Requests, r => Assert.Equal(FakeICloud.Basic("other@example.org", FakeICloud.Password), r.Authorization));
        Assert.Equal(FakeICloud.AppleId, (await db.Store.ICloudAccountAsync(deviceId))!.Credentials.AppleId);
    }

    [Fact]
    public async Task TheSameAppleIdAgain_LeavesTheCardsAlone()
    {
        var (deviceId, key) = await DeviceAsync();
        await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        await WithKnownCardAsync(deviceId);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid)).StatusCode);

        Assert.Empty(_cards.Requests);
    }

    [Fact]
    public async Task DeletingTheDevice_LeavesItsCardsStale()
    {
        var (deviceId, key) = await DeviceAsync();
        await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        await WithKnownCardAsync(deviceId);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/v1/device", key)).StatusCode);

        Assert.True(CardIsStale());
        Assert.Null(await db.Store.ICloudAccountAsync(deviceId));
    }

    [Fact]
    public async Task AnAdminRemovingAnotherDevice_LeavesItsCardsStale()
    {
        var (_, adminKey) = await DeviceAsync();
        var code = (await (await SendAsync(HttpMethod.Post, "/v1/invites", adminKey)).Content.ReadFromJsonAsync<JsonObject>(Ct))!["code"]!
            .GetValue<string>();
        var join = await (await _client.PostAsJsonAsync("/v1/join", new { code, deviceName = "Grandma" }, Ct))
            .Content.ReadFromJsonAsync<JsonObject>(Ct);
        var memberId = join!["deviceId"]!.GetValue<Guid>();
        await SendAsync(HttpMethod.Put, "/v1/device/icloud", join["deviceKey"]!.GetValue<string>(), Valid);
        await WithKnownCardAsync(memberId);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/v1/devices/{memberId}", adminKey)).StatusCode);

        Assert.True(CardIsStale());
        Assert.Null(await db.Store.ICloudAccountAsync(memberId));
    }

    [Fact]
    public async Task Status_ShowsACardWithoutAName()
    {
        var (deviceId, key) = await DeviceAsync();
        await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        var account = await db.Store.ICloudAccountAsync(deviceId);
        await db.Store.SaveICloudContactAsync(deviceId, account!.Generation, ICloudStatus.Ok, true,
            new Dictionary<string, ICloudCardState>
            {
                ["IOB"] = new(ICloudCardStates.NoName, 0, 0),
                ["BG"] = new(ICloudCardStates.Error, 1, 0),
            },
            new Dictionary<string, ICloudCardRef>());

        var cards = (await StatusAsync(key))["contact"]!["cards"]!.AsArray();

        Assert.Equal(["BG:error", "IOB:noName"], cards.Select(c => $"{c!["type"]}:{c["state"]}"));
    }

    [Fact]
    public async Task Delete_GoesOnWhenTheCardCannotBeWritten()
    {
        var (deviceId, key) = await DeviceAsync();
        await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid);
        var account = await db.Store.ICloudAccountAsync(deviceId);
        await db.Store.SaveICloudContactAsync(deviceId, account!.Generation, ICloudStatus.Ok, true,
            new Dictionary<string, ICloudCardState>(),
            new Dictionary<string, ICloudCardRef> { ["BG"] = new(new Uri(FakeCardDav.Book, "A.vcf").AbsoluteUri, "A") });
        _cards.Fail = _ => HttpStatusCode.ServiceUnavailable;

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/v1/device/icloud", key)).StatusCode);
        Assert.Null(await db.Store.ICloudAccountAsync(deviceId));
    }

    [Fact]
    public async Task Settings_TakeContactAsABoolean_AndTheHubOffersTheFeature()
    {
        var (_, key) = await DeviceAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/settings", key, new { contact = true })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, "/v1/device/settings", key, new { contact = "yes" })).StatusCode);
        Assert.Contains(HubInfo.ICloudContact, HubInfo.Features);
        var me = await (await SendAsync(HttpMethod.Get, "/v1/me", key)).Content.ReadFromJsonAsync<JsonObject>(Ct);
        Assert.Contains("icloudContact", me!["hub"]!["features"]!.AsArray().Select(f => f!.GetValue<string>()));
    }

    [Fact]
    public async Task Settings_TakeCalendarAsABoolean_AndTheStatusReportsTheCalendar()
    {
        var (id, key) = await DeviceAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/icloud", key, Valid)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, "/v1/device/settings", key, new { calendar = 1 })).StatusCode);
        Assert.Contains(HubInfo.ICloudCalendar, HubInfo.Features);
        var me = await (await SendAsync(HttpMethod.Get, "/v1/me", key)).Content.ReadFromJsonAsync<JsonObject>(Ct);
        Assert.Contains("icloudCalendar", me!["hub"]!["features"]!.AsArray().Select(f => f!.GetValue<string>()));

        // On, with the app's support: nothing until the hub has looked.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/v1/device/settings", key,
            """{"calendar": true, "features": ["receipts", "icloudCalendar"]}""")).StatusCode);
        Assert.Null((await StatusAsync(key))["calendar"]);

        var account = await db.Store.ICloudAccountAsync(id);
        await db.Store.SaveICloudCalendarAsync(id, account!.Generation, new ICloudCalendarState(ICloudCalendarStates.NotFound, 0),
            new ICloudCalendarRef(Title: "Secret calendar"), false);
        var status = await StatusAsync(key);
        Assert.Equal("notFound", status["calendar"]!["state"]!.GetValue<string>());
        Assert.Equal(0, status["calendar"]!["matches"]!.GetValue<int>());
        Assert.DoesNotContain("Secret", status.ToJsonString(), StringComparison.Ordinal);

        // The app no longer reporting the feature, or the setting off: off.
        await SendAsync(HttpMethod.Put, "/v1/device/settings", key, """{"features": ["receipts"]}""");
        Assert.Equal("off", (await StatusAsync(key))["calendar"]!["state"]!.GetValue<string>());
        await SendAsync(HttpMethod.Put, "/v1/device/settings", key, """{"calendar": false, "features": ["icloudCalendar"]}""");
        Assert.Equal("off", (await StatusAsync(key))["calendar"]!["state"]!.GetValue<string>());
    }
}
