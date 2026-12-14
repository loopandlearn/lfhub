using LFHub.Db;

namespace LFHub.Tests.Db;

/// Migrations against data written under an earlier schema.
public class MigrationTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task OnePatientPerHub_KeepsTheOldestAndMovesTheOthersDevicesToIt()
    {
        var dataSource = await db.EmptyDatabaseAsync();
        var store = new HubStore(dataSource, db.Box);
        store.Migrate(5);
        await using (var insert = dataSource.CreateCommand("""
            INSERT INTO lfhub.patients (id, name, created_at) VALUES
                ('00000000-0000-0000-0000-000000000002', 'Second', '2026-02-01Z'),
                ('00000000-0000-0000-0000-000000000001', 'First', '2026-01-01Z'),
                ('00000000-0000-0000-0000-000000000003', 'Third', '2026-03-01Z');
            INSERT INTO lfhub.devices (patient_id, name, role, key_hash) VALUES
                ('00000000-0000-0000-0000-000000000001', 'a', 'admin', 'h1'),
                ('00000000-0000-0000-0000-000000000002', 'b', 'admin', 'h2'),
                ('00000000-0000-0000-0000-000000000003', 'c', 'admin', 'h3');
            """))
            await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        store.Migrate();

        var first = Guid.Parse("00000000-0000-0000-0000-000000000001");
        Assert.Equal(first, (await store.PatientAsync())?.Id);
        await using (var count = dataSource.CreateCommand("SELECT count(*) FROM lfhub.patients"))
            Assert.Equal(1L, await count.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        Assert.Equal(3, (await store.DevicesForPatientAsync(first)).Count);
        await using (var version = dataSource.CreateCommand("SELECT max(version) FROM lfhub.schema_version"))
            Assert.Equal(HubStore.SchemaVersion, await version.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => store.CreatePatientAsync("Another"));
    }

    [Fact]
    public async Task OnePatientPerHub_MigratesAnEmptyDatabase()
    {
        var store = new HubStore(await db.EmptyDatabaseAsync(), db.Box);
        store.Migrate();
        Assert.Null(await store.PatientAsync());
        await store.CreatePatientAsync("Only");
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => store.CreatePatientAsync("Another"));
    }

    [Fact]
    public async Task DeviceICloud_IsAddedNextToTheDevicesAsTheyWere()
    {
        var dataSource = await db.EmptyDatabaseAsync();
        var store = new HubStore(dataSource, db.Box);
        store.Migrate(HubStore.SchemaVersion - 2);
        await using (var insert = dataSource.CreateCommand("""
            INSERT INTO lfhub.patients (id, name) VALUES ('00000000-0000-0000-0000-000000000001', 'Patient');
            INSERT INTO lfhub.devices (id, patient_id, name, role, key_hash, settings) VALUES
                ('00000000-0000-0000-0000-00000000000a', '00000000-0000-0000-0000-000000000001', 'a', 'member', 'h1',
                 '{"badge": true}');
            """))
            await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await using (var exists = dataSource.CreateCommand("SELECT to_regclass('lfhub.device_icloud') IS NULL"))
            Assert.Equal(true, await exists.ExecuteScalarAsync(TestContext.Current.CancellationToken));

        store.Migrate();

        var deviceId = Guid.Parse("00000000-0000-0000-0000-00000000000a");
        var device = await store.DeviceAsync(deviceId);
        Assert.Equal(Roles.Member, device!.Role);
        Assert.True(device.BadgeEnabled);
        Assert.Null(await store.ICloudStatusAsync(deviceId));
        await store.SetICloudAsync(deviceId, new LFHub.ICloud.ICloudCredentials("parent@example.org", "abcd-efgh-ijkl-mnop"),
            new ICloudEndpoints(new Uri("https://p42-contacts.icloud.com/1/carddavhome/card/")));
        Assert.Equal(ICloudStatus.Pending, (await store.ICloudStatusAsync(deviceId))!.Status);
        await using (var version = dataSource.CreateCommand("SELECT max(version) FROM lfhub.schema_version"))
            Assert.Equal(HubStore.SchemaVersion, await version.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeviceICloud_RunsAgainOnADatabaseThatHasIt()
    {
        var dataSource = await db.EmptyDatabaseAsync();
        var store = new HubStore(dataSource, db.Box);
        store.Migrate();
        var (deviceId, _) = await store.CreateDeviceAsync(await store.CreatePatientAsync("Patient"), "a", Roles.Admin);
        await store.SetICloudAsync(deviceId, new LFHub.ICloud.ICloudCredentials("parent@example.org", "abcd-efgh-ijkl-mnop"),
            new ICloudEndpoints(new Uri("https://p42-contacts.icloud.com/1/carddavhome/card/")));

        // As when the migration's number moves past another branch's migrations.
        await using (var forget = dataSource.CreateCommand("DELETE FROM lfhub.schema_version WHERE version >= @v"))
        {
            forget.Parameters.AddWithValue("v", HubStore.SchemaVersion - 1);
            await forget.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        store.Migrate();

        Assert.Equal(ICloudStatus.Pending, (await store.ICloudStatusAsync(deviceId))!.Status);
        Assert.NotNull(await store.ICloudAccountAsync(deviceId));
    }

    [Fact]
    public async Task TheNoticeColumn_IsAddedToCredentialsAlreadyThere()
    {
        var dataSource = await db.EmptyDatabaseAsync();
        var store = new HubStore(dataSource, db.Box);
        store.Migrate(HubStore.SchemaVersion - 1);
        var (deviceId, _) = await store.CreateDeviceAsync(await store.CreatePatientAsync("Patient"), "a", Roles.Admin);
        await using (var insert = dataSource.CreateCommand(
            "INSERT INTO lfhub.device_icloud (device_id, credentials_sealed, endpoints_sealed) VALUES (@id, 'x', 'y')"))
        {
            insert.Parameters.AddWithValue("id", deviceId);
            await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        store.Migrate();

        await using var read = dataSource.CreateCommand("SELECT notice_sent_at IS NULL FROM lfhub.device_icloud WHERE device_id = @id");
        read.Parameters.AddWithValue("id", deviceId);
        Assert.Equal(true, await read.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Migrate_FromSeveralHubsAtOnceRunsEachMigrationOnce()
    {
        var dataSource = await db.EmptyDatabaseAsync();
        var stores = Enumerable.Range(0, 4).Select(_ => new HubStore(dataSource, db.Box)).ToList();
        await Task.WhenAll(stores.Select(store => Task.Run(store.Migrate, TestContext.Current.CancellationToken)));
        await using var count = dataSource.CreateCommand("SELECT count(*) FROM lfhub.schema_version");
        Assert.Equal((long)HubStore.SchemaVersion, await count.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }
}
