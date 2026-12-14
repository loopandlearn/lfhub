using System.Security.Cryptography;
using LFHub.Db;
using LFHub.ICloud;

namespace LFHub.Tests.Db;

/// The iCloud account per device in HubStore, against a real Postgres (see PostgresFixture).
public class ICloudStoreTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private static readonly ICloudCredentials Credentials = new("parent@example.org", "abcd-efgh-ijkl-mnop");
    private static readonly ICloudEndpoints Endpoints = new(new Uri("https://p42-contacts.icloud.com/8172634509/carddavhome/card/"));

    private async Task<(HubStore Store, Guid PatientId, Guid DeviceId)> DeviceAsync()
    {
        var store = db.Store;
        var patientId = (await store.PatientAsync())?.Id ?? await store.CreatePatientAsync("Test patient");
        var (deviceId, _) = await store.CreateDeviceAsync(patientId, "Test phone", Roles.Admin);
        return (store, patientId, deviceId);
    }

    [Fact]
    public async Task Set_SealsAndOpensTheCredentialsAndAddresses()
    {
        var (store, _, deviceId) = await DeviceAsync();
        Assert.Null(await store.ICloudStatusAsync(deviceId));
        Assert.Null(await store.ICloudAccountAsync(deviceId));

        await store.SetICloudAsync(deviceId, Credentials, Endpoints);
        var account = await store.ICloudAccountAsync(deviceId);
        Assert.Equal(Credentials, account!.Credentials);
        Assert.Equal(Endpoints, account.Endpoints);
        var status = await store.ICloudStatusAsync(deviceId);
        Assert.Equal(ICloudStatus.Pending, status!.Status);
        Assert.Empty(status.Cards);
        Assert.Null(status.Calendar);

        var row = await db.ScalarAsync<string>(
            "SELECT credentials_sealed || endpoints_sealed FROM lfhub.device_icloud WHERE device_id = @id", ("id", deviceId));
        Assert.DoesNotContain("example.org", row, StringComparison.Ordinal);
        Assert.DoesNotContain("8172634509", row, StringComparison.Ordinal);
        Assert.DoesNotContain("parent", account.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Set_NewCredentialsStartTheStateOver()
    {
        var (store, _, deviceId) = await DeviceAsync();
        await store.SetICloudAsync(deviceId, Credentials, Endpoints);
        await db.ExecuteAsync(
            """
            UPDATE lfhub.device_icloud SET status = 'unauthorized', last_write_ok_at = now(), failing_since = now(),
                contact_state = '{"BG": {"State": "ok", "Matches": 1, "RemovedDuplicates": 12}}',
                contact_refs_sealed = 'x', calendar_state = '{"State": "ok", "Matches": 1}', calendar_ref_sealed = 'y'
            WHERE device_id = @id
            """, ("id", deviceId));
        var before = await store.ICloudStatusAsync(deviceId);
        Assert.Equal(12, before!.Cards["BG"].RemovedDuplicates);
        Assert.Equal("ok", before.Calendar!.State);

        var other = new ICloudCredentials("other@example.org", "wxyz-wxyz-wxyz-wxyz");
        await store.SetICloudAsync(deviceId, other, Endpoints);
        var after = await store.ICloudStatusAsync(deviceId);
        Assert.Equal(ICloudStatus.Pending, after!.Status);
        Assert.Null(after.LastWriteOkAt);
        Assert.Null(after.FailingSince);
        Assert.Empty(after.Cards);
        Assert.Null(after.Calendar);
        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM lfhub.device_icloud WHERE device_id = @id AND (contact_refs_sealed IS NOT NULL OR calendar_ref_sealed IS NOT NULL)",
            ("id", deviceId)));
        Assert.Equal(other, (await store.ICloudAccountAsync(deviceId))!.Credentials);
    }

    [Fact]
    public async Task Set_ANewPasswordForTheSameAppleIdKeepsTheCardsAndCalendar()
    {
        var (store, _, deviceId) = await DeviceAsync();
        var first = await store.SetICloudAsync(deviceId, Credentials, Endpoints);
        await db.ExecuteAsync(
            """
            UPDATE lfhub.device_icloud SET status = 'unauthorized', last_write_ok_at = now(), failing_since = now(),
                contact_state = '{"BG": {"State": "ok", "Matches": 1, "RemovedDuplicates": 12}}',
                contact_refs_sealed = 'x', calendar_state = '{"State": "ok", "Matches": 1}', calendar_ref_sealed = 'y'
            WHERE device_id = @id
            """, ("id", deviceId));

        var newPassword = new ICloudCredentials("Parent@Example.org", "qrst-uvwx-qrst-uvwx");
        var second = await store.SetICloudAsync(deviceId, newPassword, Endpoints);
        Assert.NotEqual(first, second);
        var after = await store.ICloudStatusAsync(deviceId);
        Assert.Equal(ICloudStatus.Pending, after!.Status);
        Assert.Null(after.FailingSince);
        Assert.NotNull(after.LastWriteOkAt);
        Assert.Equal(12, after.Cards["BG"].RemovedDuplicates);
        Assert.Equal("ok", after.Calendar!.State);
        Assert.Equal(1L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM lfhub.device_icloud WHERE device_id = @id AND contact_refs_sealed = 'x' AND calendar_ref_sealed = 'y'",
            ("id", deviceId)));
        Assert.Equal(newPassword, (await store.ICloudAccountAsync(deviceId))!.Credentials);
    }

    [Fact]
    public async Task RecordStatus_TakesOnlyTheCurrentGeneration()
    {
        var (store, _, deviceId) = await DeviceAsync();
        var old = (await store.SetICloudAsync(deviceId, Credentials, Endpoints))!.Value;
        Assert.Equal(old, (await store.ICloudAccountAsync(deviceId))!.Generation);
        var current = (await store.SetICloudAsync(deviceId, Credentials, Endpoints))!.Value;
        Assert.NotEqual(old, current);

        Assert.False(await store.RecordICloudStatusAsync(deviceId, old, ICloudStatus.Unauthorized, wrote: false));
        Assert.Equal(ICloudStatus.Pending, (await store.ICloudStatusAsync(deviceId))!.Status);

        Assert.True(await store.RecordICloudStatusAsync(deviceId, current, ICloudStatus.Ok, wrote: true));
        var status = await store.ICloudStatusAsync(deviceId);
        Assert.Equal(ICloudStatus.Ok, status!.Status);
        Assert.NotNull(status.LastWriteOkAt);

        Assert.True(await store.RecordICloudStatusAsync(deviceId, current, ICloudStatus.Throttled, wrote: false));
        Assert.NotNull((await store.ICloudStatusAsync(deviceId))!.FailingSince);

        // Removed and set again: the earlier generation stays out.
        await store.DeleteICloudAsync(deviceId);
        Assert.False(await store.RecordICloudStatusAsync(deviceId, current, ICloudStatus.Ok, wrote: true));
        var again = (await store.SetICloudAsync(deviceId, Credentials, Endpoints))!.Value;
        Assert.NotEqual(current, again);
        Assert.False(await store.RecordICloudStatusAsync(deviceId, current, ICloudStatus.Ok, wrote: true));
        Assert.Equal(ICloudStatus.Pending, (await store.ICloudStatusAsync(deviceId))!.Status);
    }

    [Theory]
    [InlineData("[]", "[]")]
    [InlineData("{\"BG\": 5}", "{\"State\": 5}")]
    [InlineData("{\"BG\": {\"Matches\": \"x\"}}", "\"text\"")]
    [InlineData("{\"BG\": {}}", "{}")]
    public async Task Status_StateOfAnotherShapeReadsAsNone(string contactState, string calendarState)
    {
        var (store, _, deviceId) = await DeviceAsync();
        await store.SetICloudAsync(deviceId, Credentials, Endpoints);
        await db.ExecuteAsync("UPDATE lfhub.device_icloud SET contact_state = @c::jsonb, calendar_state = @k::jsonb WHERE device_id = @id",
            ("c", contactState), ("k", calendarState), ("id", deviceId));
        var status = await store.ICloudStatusAsync(deviceId);
        Assert.Empty(status!.Cards);
        Assert.Null(status.Calendar);
    }

    [Fact]
    public async Task Set_ForADeviceThatIsGoneIsNull()
    {
        var (store, patientId, deviceId) = await DeviceAsync();
        await store.DeletePatientDeviceAsync(patientId, deviceId);
        Assert.Null(await store.SetICloudAsync(deviceId, Credentials, Endpoints));
    }

    [Fact]
    public void SecretBox_OpensChecksWithoutOpening()
    {
        var sealedText = db.Box.Seal("secret");
        Assert.True(db.Box.Opens(sealedText));
        Assert.False(new SecretBox(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))).Opens(sealedText));
        Assert.False(db.Box.Opens("not base64!"));
        Assert.False(db.Box.Opens(Convert.ToBase64String(new byte[10])));
        var tampered = Convert.FromBase64String(sealedText);
        tampered[^1] ^= 1;
        Assert.False(db.Box.Opens(Convert.ToBase64String(tampered)));
    }

    [Fact]
    public async Task CredentialsThatDoNotOpen_NeedThePasswordAgainAndDoNotFailTheHub()
    {
        var dataSource = await db.EmptyDatabaseAsync();
        var store = new HubStore(dataSource, db.Box);
        store.Migrate();
        var (deviceId, _) = await store.CreateDeviceAsync(await store.CreatePatientAsync("Test patient"), "Test phone", Roles.Admin);
        await store.SetICloudAsync(deviceId, Credentials, Endpoints);
        var otherKey = new HubStore(dataSource, new SecretBox(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));

        Assert.Equal(ICloudStatus.NeedsPassword, (await otherKey.ICloudStatusAsync(deviceId))!.Status);
        Assert.Null(await otherKey.ICloudAccountAsync(deviceId));
        Assert.Equal(0, await otherKey.UnopenedSecretsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Replace_KeepsTheAccountAndCopy_LeavesItBehind()
    {
        var (store, patientId, deviceId) = await DeviceAsync();
        await store.SetICloudAsync(deviceId, Credentials, Endpoints);

        Assert.NotNull(await store.ReplaceDeviceAsync(patientId, deviceId, "New phone"));
        Assert.Equal(Credentials, (await store.ICloudAccountAsync(deviceId))!.Credentials);

        var (copyId, _) = (await store.CopyDeviceAsync(patientId, deviceId, "Copy", Roles.Member))!.Value;
        Assert.Null(await store.ICloudStatusAsync(copyId));
        Assert.Null(await store.ICloudAccountAsync(copyId));
    }

    [Fact]
    public async Task DeletingTheDevice_RemovesTheAccount()
    {
        var (store, patientId, deviceId) = await DeviceAsync();
        await store.SetICloudAsync(deviceId, Credentials, Endpoints);
        Assert.True(await store.DeletePatientDeviceAsync(patientId, deviceId));
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM lfhub.device_icloud WHERE device_id = @id", ("id", deviceId)));
        Assert.False(await store.DeleteICloudAsync(deviceId));
    }

    [Fact]
    public async Task ContactWrite_IsRecordedSealed_AndReadBackWithTheAccount()
    {
        var (store, _, deviceId) = await DeviceAsync();
        var generation = (await store.SetICloudAsync(deviceId, Credentials, Endpoints))!.Value;
        var made = new DateTime(2026, 12, 13, 18, 0, 0, DateTimeKind.Utc);
        var cards = new Dictionary<string, ICloudCardState>
        {
            ["BG"] = new(ICloudCardStates.Ok, 3, 2, CleanupPending: true),
            ["IOB"] = new(ICloudCardStates.Created, 0, 0, made),
        };
        var refs = new Dictionary<string, ICloudCardRef>
        {
            ["BG"] = new("https://p42-contacts.icloud.com/8172634509/carddavhome/card/A.vcf", "A"),
        };

        Assert.True(await store.SaveICloudContactAsync(deviceId, generation, ICloudStatus.Ok, true, cards, refs));

        var account = await store.ICloudAccountAsync(deviceId);
        Assert.Equal(ICloudStatus.Ok, account!.Status);
        Assert.Equal(cards, account.Cards);
        Assert.Equal(refs, account.Refs);
        var status = await store.ICloudStatusAsync(deviceId);
        Assert.NotNull(status!.LastWriteOkAt);
        Assert.Null(status.FailingSince);
        Assert.Equal(2, status.Cards["BG"].RemovedDuplicates);
        var sealedRefs = await db.ScalarAsync<string>(
            "SELECT contact_refs_sealed FROM lfhub.device_icloud WHERE device_id = @id", ("id", deviceId));
        Assert.DoesNotContain("8172634509", sealedRefs, StringComparison.Ordinal);
        Assert.DoesNotContain("A.vcf", sealedRefs, StringComparison.Ordinal);

        Assert.True(await store.SaveICloudContactAsync(deviceId, generation, ICloudStatus.Throttled, false, cards, refs));
        status = await store.ICloudStatusAsync(deviceId);
        Assert.Equal(ICloudStatus.Throttled, status!.Status);
        Assert.NotNull(status.FailingSince);
        Assert.NotNull(status.LastWriteOkAt);
    }

    [Fact]
    public async Task ContactWrite_UnderOldCredentials_RecordsNothing()
    {
        var (store, _, deviceId) = await DeviceAsync();
        var old = (await store.SetICloudAsync(deviceId, Credentials, Endpoints))!.Value;
        await store.SetICloudAsync(deviceId, Credentials, Endpoints);

        Assert.False(await store.SaveICloudContactAsync(deviceId, old, ICloudStatus.Ok, true,
            new Dictionary<string, ICloudCardState> { ["BG"] = new(ICloudCardStates.Ok, 1, 0) }, new Dictionary<string, ICloudCardRef>()));
        Assert.False(await store.MarkICloudUnauthorizedAsync(deviceId, old));
        var status = await store.ICloudStatusAsync(deviceId);
        Assert.Equal(ICloudStatus.Pending, status!.Status);
        Assert.Empty(status.Cards);
    }

    [Fact]
    public async Task Unauthorized_IsMarkedOnce()
    {
        var (store, _, deviceId) = await DeviceAsync();
        var generation = (await store.SetICloudAsync(deviceId, Credentials, Endpoints))!.Value;

        Assert.True(await store.MarkICloudUnauthorizedAsync(deviceId, generation));
        Assert.False(await store.MarkICloudUnauthorizedAsync(deviceId, generation));
        Assert.Equal(ICloudStatus.Unauthorized, (await store.ICloudAccountAsync(deviceId))!.Status);

        var next = (await store.SetICloudAsync(deviceId, Credentials, Endpoints))!.Value;
        Assert.Equal(ICloudStatus.Pending, (await store.ICloudAccountAsync(deviceId))!.Status);
        Assert.True(await store.MarkICloudUnauthorizedAsync(deviceId, next));
    }

    [Fact]
    public async Task TheNotice_IsRecordedForItsGeneration_AndClearedByNewCredentials()
    {
        var (store, _, deviceId) = await DeviceAsync();
        var generation = (await store.SetICloudAsync(deviceId, Credentials, Endpoints))!.Value;
        Assert.Null((await store.ICloudAccountAsync(deviceId))!.NoticeSentAt);

        Assert.False(await store.MarkICloudNoticeSentAsync(deviceId, generation + 1));
        Assert.True(await store.MarkICloudNoticeSentAsync(deviceId, generation));
        Assert.NotNull((await store.ICloudAccountAsync(deviceId))!.NoticeSentAt);

        await store.SetICloudAsync(deviceId, Credentials, Endpoints);
        Assert.Null((await store.ICloudAccountAsync(deviceId))!.NoticeSentAt);
    }

    [Fact]
    public async Task ACardsName_IsKeptWithItsAddress()
    {
        var (store, _, deviceId) = await DeviceAsync();
        var generation = (await store.SetICloudAsync(deviceId, Credentials, Endpoints))!.Value;
        var href = "https://p42-contacts.icloud.com/1/carddavhome/card/a.vcf";
        await store.SaveICloudContactAsync(deviceId, generation, ICloudStatus.Ok, true,
            new Dictionary<string, ICloudCardState> { ["BG"] = new(ICloudCardStates.NoName, 0, 0) },
            new Dictionary<string, ICloudCardRef> { ["BG"] = new(href, "A", "LoopFollow - BG") });

        var account = await store.ICloudAccountAsync(deviceId);
        Assert.Equal(new ICloudCardRef(href, "A", "LoopFollow - BG"), account!.Refs!["BG"]);
        Assert.Equal(ICloudCardStates.NoName, account.Cards!["BG"].State);
    }

    [Fact]
    public async Task CardAddressesThatDoNotOpen_ReadAsNone()
    {
        var (store, _, deviceId) = await DeviceAsync();
        await store.SetICloudAsync(deviceId, Credentials, Endpoints);
        await db.ExecuteAsync("UPDATE lfhub.device_icloud SET contact_refs_sealed = 'bm90IHNlYWxlZA==' WHERE device_id = @id",
            ("id", deviceId));
        var account = await store.ICloudAccountAsync(deviceId);
        Assert.NotNull(account);
        Assert.Empty(account.Refs!);
    }

    [Fact]
    public async Task Calendar_IsSavedSealed_UnderItsGeneration_AndKeptForTheSameAccount()
    {
        var (store, _, deviceId) = await DeviceAsync();
        var generation = (await store.SetICloudAsync(deviceId, Credentials, Endpoints))!.Value;
        var calendarRef = new ICloudCalendarRef("https://p42-caldav.icloud.com/8172634509/calendars/",
            "https://p42-caldav.icloud.com/8172634509/calendars/home/", "Private title",
            "https://p42-caldav.icloud.com/8172634509/calendars/home/lfhub-x.ics");

        Assert.True(await store.SaveICloudCalendarAsync(deviceId, generation,
            new ICloudCalendarState(ICloudCalendarStates.Ok, 1), calendarRef, true));

        var account = await store.ICloudAccountAsync(deviceId);
        Assert.Equal(calendarRef, account!.CalendarRef);
        Assert.Equal(new ICloudCalendarState(ICloudCalendarStates.Ok, 1), account.Calendar);
        var status = await store.ICloudStatusAsync(deviceId);
        Assert.Equal(new ICloudCalendarState(ICloudCalendarStates.Ok, 1), status!.Calendar);
        Assert.NotNull(status.LastWriteOkAt);
        Assert.Equal(ICloudStatus.Pending, status.Status);
        var row = await db.ScalarAsync<string>(
            "SELECT calendar_ref_sealed || calendar_state::text FROM lfhub.device_icloud WHERE device_id = @id", ("id", deviceId));
        Assert.DoesNotContain("Private", row, StringComparison.Ordinal);
        Assert.DoesNotContain("8172634509", row, StringComparison.Ordinal);
        Assert.DoesNotContain("Private", calendarRef.ToString(), StringComparison.Ordinal);

        // Another generation records nothing.
        Assert.False(await store.SaveICloudCalendarAsync(deviceId, generation + 1, null, new ICloudCalendarRef(), false));
        Assert.Equal(calendarRef, (await store.ICloudAccountAsync(deviceId))!.CalendarRef);

        // A new password for the same Apple ID keeps it; another Apple ID starts over.
        await store.SetICloudAsync(deviceId, Credentials with { AppPassword = "qrst-uvwx-yzab-cdef" }, Endpoints);
        Assert.Equal(calendarRef, (await store.ICloudAccountAsync(deviceId))!.CalendarRef);
        await store.SetICloudAsync(deviceId, new ICloudCredentials("other@example.org", "qrst-uvwx-yzab-cdef"), Endpoints);
        account = await store.ICloudAccountAsync(deviceId);
        Assert.Null(account!.CalendarRef);
        Assert.Null(account.Calendar);
    }
}
