using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using LFHub.Api;
using LFHub.Apns;
using LFHub.Db;
using LFHub.Engine;
using LFHub.Engine.Alarms;
using LFHub.Tests.Db;
using LFHub.Tests.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LFHub.Tests.Api;

/// The mode token and mode report routes on a test server, over the real store (see PostgresFixture).
public sealed class ModeApiTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string SetupToken = "setup-token-for-tests";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
    private WebApplication? _app;
    private HttpClient _client = null!;
    private HubEngine _engine = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _ = db.DataSource;
        var store = db.Store;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(_time);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<IHubStore>(store);
        builder.Services.AddSingleton(new HubLogBuffer());
        builder.Services.AddSingleton<IApnsClient>(new FakeApns());
        builder.Services.AddSingleton<HubEngine>();
        _app = builder.Build();
        HubApi.Map(_app, SetupToken);
        await _app.StartAsync(Ct);
        _client = _app.GetTestClient();
        _engine = _app.Services.GetRequiredService<HubEngine>();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }

    private async Task<(Guid Id, string Key)> DeviceAsync()
    {
        var response = await _client.PostAsJsonAsync("/v1/claim",
            new { setupToken = SetupToken, patientName = "Test patient", deviceName = "Test phone" }, Ct);
        response.EnsureSuccessStatusCode();
        var claim = await response.Content.ReadFromJsonAsync<JsonObject>(Ct);
        return (claim!["deviceId"]!.GetValue<Guid>(), claim["deviceKey"]!.GetValue<string>());
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? key, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body is string raw) request.Content = new StringContent(raw, Encoding.UTF8, "application/json");
        else if (body is not null) request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request, Ct);
    }

    private async Task<string> TokenAsync(string key)
    {
        var response = await SendAsync(HttpMethod.Post, "/v1/device/modetoken", key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!["token"]!.GetValue<string>();
    }

    private static string Stamp(DateTime at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private async Task<HttpResponseMessage> ReportAsync(string token, string? modeId, DateTime reportedAt) =>
        await SendAsync(HttpMethod.Put, $"/v1/mode/{token}", null,
            $$"""{"modeId":{{(modeId is null ? "null" : $"\"{modeId}\"")}},"reportedAt":"{{Stamp(reportedAt)}}"}""");

    private async Task<JsonObject> ReportOkAsync(string token, string? modeId, DateTime reportedAt)
    {
        var response = await ReportAsync(token, modeId, reportedAt);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!;
    }

    private async Task UploadFocusAlarmsAsync(string key)
    {
        var low = Alarm.Create(AlarmType.Low);
        low.ModeLevels = new Dictionary<string, AlarmModeLevel> { ["default"] = AlarmModeLevel.Repeat, ["night"] = AlarmModeLevel.Off };
        var config = new AlarmConfiguration
        {
            ModeSource = AlarmModeSource.Focus,
            Modes = [new("default", "Default", "bell"), new("night", "Night", "moon")],
        };
        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(HttpMethod.Put, "/v1/device/alarms", key, AlarmSettingsJson.Serialize([low], config, "5.0.0"))).StatusCode);
    }

    private Task<int> AlarmRevAsync(Guid id) =>
        db.ScalarAsync<int>("SELECT alarm_rev FROM lfhub.devices WHERE id = @id", ("id", id));

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    [Fact]
    public async Task HubAdvertisesModes()
    {
        var (_, key) = await DeviceAsync();
        var me = await (await SendAsync(HttpMethod.Get, "/v1/me", key)).Content.ReadFromJsonAsync<JsonObject>(Ct);
        Assert.Contains("modes", me!["hub"]!["features"]!.AsArray().Select(f => f!.GetValue<string>()));
    }

    [Fact]
    public async Task ModeToken_NeedsTheDeviceKeyAndIsHexAndStoredAsAHash()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/v1/device/modetoken", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, "/v1/device/modetoken", "lfh_wrong")).StatusCode);
        var (id, key) = await DeviceAsync();
        var token = await TokenAsync(key);
        Assert.Matches("^[0-9a-f]{32}$", token);
        Assert.Equal(AlarmReceipts.Hash(token),
            await db.ScalarAsync<string>("SELECT mode_token_hash FROM lfhub.devices WHERE id = @id", ("id", id)));
    }

    [Fact]
    public async Task NewToken_ReplacesTheOldOne()
    {
        var (_, key) = await DeviceAsync();
        var first = await TokenAsync(key);
        var second = await TokenAsync(key);
        Assert.NotEqual(first, second);
        Assert.Equal(HttpStatusCode.NotFound, (await ReportAsync(first, "night", Now)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(second, "night", Now)).StatusCode);
    }

    [Fact]
    public async Task ReplacedOrRemovedDevice_LosesItsToken()
    {
        var (id, key) = await DeviceAsync();
        var token = await TokenAsync(key);
        await ReportOkAsync(token, "night", Now);
        var replaced = await _client.PostAsJsonAsync("/v1/claim", new { setupToken = SetupToken, replace = id }, Ct);
        replaced.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await ReportAsync(token, "night", Now)).StatusCode);
        var newKey = (await replaced.Content.ReadFromJsonAsync<JsonObject>(Ct))!["deviceKey"]!.GetValue<string>();
        var me = await (await SendAsync(HttpMethod.Get, "/v1/me", newKey)).Content.ReadFromJsonAsync<JsonObject>(Ct);
        Assert.Null(me!["device"]!["mode"]!["id"]);

        var token2 = await TokenAsync(newKey);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, "/v1/device", newKey)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ReportAsync(token2, "night", Now)).StatusCode);
    }

    [Fact]
    public async Task Report_SetsTheModeShownInMe()
    {
        var (_, key) = await DeviceAsync();
        var me = await (await SendAsync(HttpMethod.Get, "/v1/me", key)).Content.ReadFromJsonAsync<JsonObject>(Ct);
        var mode = me!["device"]!["mode"]!;
        Assert.Null(mode["id"]);
        Assert.True(mode["known"]!.GetValue<bool>());
        Assert.Equal("default", mode["effective"]!.GetValue<string>());
        Assert.Null(mode["reportedAt"]);

        await UploadFocusAlarmsAsync(key);
        var token = await TokenAsync(key);
        var reportedAt = Now.AddSeconds(-2).AddMilliseconds(250);
        var answer = await ReportOkAsync(token, "night", reportedAt);
        Assert.Equal("night", answer["modeId"]!.GetValue<string>());
        Assert.True(answer["known"]!.GetValue<bool>());
        Assert.Equal("night", answer["effective"]!.GetValue<string>());
        Assert.True(answer["applied"]!.GetValue<bool>());
        Assert.Equal(reportedAt, answer["reportedAt"]!.GetValue<DateTime>().ToUniversalTime());
        Assert.Equal(Now, answer["receivedAt"]!.GetValue<DateTime>().ToUniversalTime());

        me = await (await SendAsync(HttpMethod.Get, "/v1/me", key)).Content.ReadFromJsonAsync<JsonObject>(Ct);
        mode = me!["device"]!["mode"]!;
        Assert.Equal("night", mode["id"]!.GetValue<string>());
        Assert.True(mode["known"]!.GetValue<bool>());
        Assert.Equal("night", mode["effective"]!.GetValue<string>());
        Assert.Equal(reportedAt, mode["reportedAt"]!.GetValue<DateTime>().ToUniversalTime());
    }

    [Fact]
    public async Task UnknownId_IsStoredButResolvesToDefault()
    {
        var (_, key) = await DeviceAsync();
        await UploadFocusAlarmsAsync(key);
        var token = await TokenAsync(key);
        var answer = await ReportOkAsync(token, "5B0E1A2C-DELETED", Now);
        Assert.Equal("5B0E1A2C-DELETED", answer["modeId"]!.GetValue<string>());
        Assert.False(answer["known"]!.GetValue<bool>());
        Assert.Equal("default", answer["effective"]!.GetValue<string>());

        var none = await ReportOkAsync(token, null, Now.AddSeconds(1));
        Assert.Null(none["modeId"]);
        Assert.True(none["known"]!.GetValue<bool>());
        Assert.Equal("default", none["effective"]!.GetValue<string>());
    }

    [Fact]
    public async Task OlderReport_IsIgnored()
    {
        var (_, key) = await DeviceAsync();
        await UploadFocusAlarmsAsync(key);
        var token = await TokenAsync(key);
        var at = Now.AddSeconds(-10);
        await ReportOkAsync(token, "night", at);

        var late = await ReportOkAsync(token, null, at.AddSeconds(-5));
        Assert.False(late["applied"]!.GetValue<bool>());
        Assert.Equal("night", late["modeId"]!.GetValue<string>());
        Assert.Equal(at, late["reportedAt"]!.GetValue<DateTime>().ToUniversalTime());

        var same = await ReportOkAsync(token, "night", at);
        Assert.True(same["applied"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Change_MovesTheAlarmRevisionAndKicks_RepeatDoesNot()
    {
        var (id, key) = await DeviceAsync();
        var token = await TokenAsync(key);
        var rev = await AlarmRevAsync(id);
        var kicks = _engine.PendingKicks;

        await ReportOkAsync(token, "night", Now);
        Assert.Equal(rev + 1, await AlarmRevAsync(id));
        Assert.Equal(kicks + 1, _engine.PendingKicks);

        await ReportOkAsync(token, "night", Now.AddSeconds(1));
        Assert.Equal(rev + 1, await AlarmRevAsync(id));
        Assert.Equal(kicks + 1, _engine.PendingKicks);

        await ReportOkAsync(token, null, Now.AddSeconds(2));
        Assert.Equal(rev + 2, await AlarmRevAsync(id));
        Assert.Equal(kicks + 2, _engine.PendingKicks);

        // A late report changes nothing.
        await ReportOkAsync(token, "night", Now.AddSeconds(-30));
        Assert.Equal(rev + 2, await AlarmRevAsync(id));
        Assert.Equal(kicks + 2, _engine.PendingKicks);
    }

    [Fact]
    public async Task BadRequests_AreRefused()
    {
        var (_, key) = await DeviceAsync();
        var token = await TokenAsync(key);
        Assert.Equal(HttpStatusCode.NotFound, (await ReportAsync("not-a-token", "night", Now)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ReportAsync(AlarmReceipts.NewToken(), "night", Now)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await SendAsync(HttpMethod.Put, $"/v1/mode/{token}", null, """{"modeId":"night"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await SendAsync(HttpMethod.Put, $"/v1/mode/{token}", null, """{"modeId":"night","reportedAt":"yesterday"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ReportAsync(token, new string('x', 65), Now)).StatusCode);

        // A missing modeId is Default.
        var answer = await SendAsync(HttpMethod.Put, $"/v1/mode/{token}", null, $$"""{"reportedAt":"{{Stamp(Now)}}"}""");
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Null((await answer.Content.ReadFromJsonAsync<JsonObject>(Ct))!["modeId"]);
    }

    [Fact]
    public async Task ClockAhead_IsKeptAsTheArrivalTime_AndACorrectedClockIsTaken()
    {
        var (_, key) = await DeviceAsync();
        var token = await TokenAsync(key);
        var ahead = await ReportOkAsync(token, "night", Now.AddHours(1));
        Assert.Equal(Now, ahead["reportedAt"]!.GetValue<DateTime>().ToUniversalTime());

        _time.Advance(TimeSpan.FromMinutes(1));
        var corrected = await ReportOkAsync(token, null, Now.AddSeconds(-1));
        Assert.True(corrected["applied"]!.GetValue<bool>());
        Assert.Null(corrected["modeId"]);
    }

    [Fact]
    public async Task NewToken_ClearsTheReportTime()
    {
        var (_, key) = await DeviceAsync();
        await ReportOkAsync(await TokenAsync(key), "night", Now);
        var token = await TokenAsync(key);
        var earlier = await ReportOkAsync(token, null, Now.AddMinutes(-5));
        Assert.True(earlier["applied"]!.GetValue<bool>());
        Assert.Null(earlier["modeId"]);
    }

    [Fact]
    public async Task UnknownTokens_DoNotLimitKnownOnes()
    {
        var (_, key) = await DeviceAsync();
        var token = await TokenAsync(key);
        for (var i = 0; i < 240; i++)
            Assert.Equal(HttpStatusCode.NotFound, (await ReportAsync(AlarmReceipts.NewToken(), "night", Now)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await ReportAsync(AlarmReceipts.NewToken(), "night", Now)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(token, "night", Now)).StatusCode);
    }

    [Fact]
    public async Task Handled_ClearsTheCurrentAlarmLevel()
    {
        var (id, _) = await DeviceAsync();
        var alarmId = Guid.NewGuid();
        var state = new AlarmState { CurrentAlarmId = alarmId, CurrentAlarmLevel = AlarmModeLevel.Silent };
        await db.ExecuteAsync("UPDATE lfhub.devices SET alarm_state = @s::jsonb WHERE id = @id",
            ("s", System.Text.Json.JsonSerializer.Serialize(state)), ("id", id));
        await db.Store.AlarmHandledAsync(id, alarmId);
        var json = await db.ScalarAsync<string>("SELECT alarm_state::text FROM lfhub.devices WHERE id = @id", ("id", id));
        var after = System.Text.Json.JsonSerializer.Deserialize<AlarmState>(json!)!;
        Assert.Null(after.CurrentAlarmId);
        Assert.Null(after.CurrentAlarmLevel);
    }

    [Fact]
    public async Task Since_MovesOnlyWhenTheModeChanges()
    {
        var (_, key) = await DeviceAsync();
        var token = await TokenAsync(key);
        var first = Now.AddSeconds(-30);
        Assert.Equal(first, (await ReportOkAsync(token, "night", first))["since"]!.GetValue<DateTime>().ToUniversalTime());

        _time.Advance(TimeSpan.FromMinutes(5));
        var again = await ReportOkAsync(token, "night", Now);
        Assert.Equal(Now, again["reportedAt"]!.GetValue<DateTime>().ToUniversalTime());
        Assert.Equal(first, again["since"]!.GetValue<DateTime>().ToUniversalTime());
        var me = await (await SendAsync(HttpMethod.Get, "/v1/me", key)).Content.ReadFromJsonAsync<JsonObject>(Ct);
        Assert.Equal(first, me!["device"]!["mode"]!["since"]!.GetValue<DateTime>().ToUniversalTime());

        // A new token keeps the held mode and its since.
        token = await TokenAsync(key);
        Assert.Equal(first, (await ReportOkAsync(token, "night", Now))["since"]!.GetValue<DateTime>().ToUniversalTime());

        _time.Advance(TimeSpan.FromMinutes(1));
        var changed = await ReportOkAsync(token, null, Now);
        Assert.Equal(Now, changed["since"]!.GetValue<DateTime>().ToUniversalTime());

        // A late report is not taken and leaves since as it is.
        var late = await ReportOkAsync(token, "night", Now.AddMinutes(-1));
        Assert.Equal(Now, late["since"]!.GetValue<DateTime>().ToUniversalTime());
    }

    [Fact]
    public async Task Reports_AreLimitedPerToken()
    {
        var (_, key) = await DeviceAsync();
        var token = await TokenAsync(key);
        for (var i = 0; i < 30; i++) Assert.Equal(HttpStatusCode.OK, (await ReportAsync(token, "night", Now)).StatusCode);
        var limited = await ReportAsync(token, "night", Now);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("60", limited.Headers.RetryAfter?.ToString());

        var other = await TokenAsync((await DeviceAsync()).Key);
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(other, "night", Now)).StatusCode);
        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(HttpStatusCode.OK, (await ReportAsync(token, "night", Now)).StatusCode);
    }
}
