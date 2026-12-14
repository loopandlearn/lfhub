using System.Text.Json;
using System.Text.Json.Nodes;
using LFHub.Api;
using LFHub.ICloud;
using Npgsql;

namespace LFHub.Db;

/// <summary>What the hub reports about a device's iCloud writing (<c>status</c> in the API).</summary>
public static class ICloudStatus
{
    /// Nothing written yet.
    public const string Pending = "pending";
    public const string Ok = "ok";
    /// iCloud answered 401; nothing more is written until new credentials are set.
    public const string Unauthorized = "unauthorized";
    public const string Throttled = "throttled";
    public const string Unreachable = "unreachable";
    /// The stored credentials do not open under the master key; the app has to send them again.
    public const string NeedsPassword = "needsPassword";
    /// The app has uploaded no time zone this hub knows, so the time on the images would be wrong; nothing is written.
    public const string NoTimeZone = "noTimeZone";
}

/// <summary>The account's addresses, found by discovery when the credentials were set.</summary>
public sealed record ICloudEndpoints(Uri AddressBook)
{
    /// Leaves out the address, which carries the account's id.
    public override string ToString() => "ICloudEndpoints { }";
}

/// <summary>A device's iCloud account: the credentials and the addresses discovery found.</summary>
/// <param name="Generation">Set anew each time credentials are set; a status is recorded only under the current one.</param>
/// <param name="Cards">The contact cards' state per card type.</param>
/// <param name="Refs">Where each card type's card is, once found or created.</param>
/// <param name="Calendar">The calendar's state; null until the calendar has been looked for.</param>
/// <param name="CalendarRef">Where the calendar and the event are; null until the calendar home has been found.</param>
public sealed record ICloudAccount(
    ICloudCredentials Credentials,
    ICloudEndpoints? Endpoints,
    long Generation,
    string Status = ICloudStatus.Pending,
    IReadOnlyDictionary<string, ICloudCardState>? Cards = null,
    IReadOnlyDictionary<string, ICloudCardRef>? Refs = null,
    DateTime? NoticeSentAt = null,
    ICloudCalendarState? Calendar = null,
    ICloudCalendarRef? CalendarRef = null)
{
    /// Leaves out the credentials and addresses.
    public override string ToString() => $"ICloudAccount {{ Generation = {Generation}, Status = {Status} }}";
}

/// <summary>What the hub knows about one card type's card (<see cref="State"/>).</summary>
public static class ICloudCardStates
{
    /// The card was found and is written.
    public const string Ok = "ok";
    /// The hub made the card, none being there.
    public const string Created = "created";
    /// More than one card has the name and the extra ones may not be removed; nothing is written.
    public const string Ambiguous = "ambiguous";
    /// The card was made within the last day and is gone again; no other is made until the settings change.
    public const string Missing = "missing";
    /// The settings ask for the card but the app uploaded no name for it that ends in its type; nothing is written.
    public const string NoName = "noName";
    /// iCloud refused this card's write (a 403, a card that is not a vCard, one that keeps changing); it is tried again later.
    public const string Error = "error";
}

/// <summary>One contact card's state as stored per card type (BG, Trend, Delta, IOB).</summary>
/// <param name="Matches">Cards with the name at the last search.</param>
/// <param name="RemovedDuplicates">Cards with the name the hub removed since the credentials were set.</param>
/// <param name="CreatedAt">When the hub last made a card of this type.</param>
/// <param name="CleanupPending">Duplicates are left to remove; the next write searches again.</param>
public sealed record ICloudCardState(string State, int Matches, int RemovedDuplicates, DateTime? CreatedAt = null,
    bool CleanupPending = false);

/// <summary>A card's address, UID and the name it was found by, stored sealed: the address carries the account's id.</summary>
public sealed record ICloudCardRef(string Href, string Uid, string? Name = null)
{
    public override string ToString() => "ICloudCardRef { }";
}

/// <summary>What the hub knows about the calendar it writes the event to (<see cref="ICloudCalendarState.State"/>).</summary>
public static class ICloudCalendarStates
{
    /// The calendar was found; the event is written to it.
    public const string Ok = "ok";
    /// The device's calendar setting or the app's support for it is off (reported, never stored).
    public const string Off = "off";
    /// No writable event calendar in iCloud has the chosen title, or the app has none chosen; nothing is written.
    public const string NotFound = "notFound";
    /// More than one writable event calendar in iCloud has the chosen title; nothing is written.
    public const string Ambiguous = "ambiguous";
    /// The chosen calendar is not in iCloud; nothing is written.
    public const string NotICloud = "notICloud";
    /// iCloud refused the event or the calendar's request; it is tried again later.
    public const string Error = "error";
}

/// <summary>The calendar event's state as stored.</summary>
/// <param name="Matches">Writable event calendars with the chosen title at the last search.</param>
public sealed record ICloudCalendarState(string State, int Matches);

/// <summary>
/// The account's calendar home, the calendar found for <see cref="Title"/> and the event the hub
/// wrote to it (null when there is none), stored sealed: the addresses carry the account's id and
/// the title is the user's own text.
/// </summary>
public sealed record ICloudCalendarRef(string? Home = null, string? Calendar = null, string? Title = null, string? Event = null)
{
    public override string ToString() => $"ICloudCalendarRef {{ Event = {Event is not null} }}";
}

/// <summary>A device's iCloud state without anything secret.</summary>
/// <param name="Cards">Per card type; empty until a card has been looked for.</param>
/// <param name="Calendar">Null until the calendar has been looked for.</param>
public sealed record ICloudAccountStatus(
    string Status,
    DateTime? StatusAt,
    DateTime? LastWriteOkAt,
    DateTime? FailingSince,
    IReadOnlyDictionary<string, ICloudCardState> Cards,
    ICloudCalendarState? Calendar);

public sealed partial class HubStore
{
    private const string ICloudCredentialsWhat = "iCloud credentials";

    /// <summary>
    /// Stores the device's iCloud credentials and the addresses discovery found, sealed, with
    /// a new generation and the status pending. For the same Apple ID (a new app-specific
    /// password) the cards' and the calendar's addresses and state stay; for another Apple ID,
    /// or when the stored credentials do not open, they start over. Null when the device is gone.
    /// </summary>
    public async Task<long?> SetICloudAsync(Guid deviceId, ICloudCredentials credentials, ICloudEndpoints endpoints)
    {
        await using var conn = await _ds.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var sameAccount = false;
        await using (var read = new NpgsqlCommand(
                         "SELECT credentials_sealed FROM lfhub.device_icloud WHERE device_id = @id FOR UPDATE", conn, tx))
        {
            read.Parameters.AddWithValue("id", deviceId);
            if (await read.ExecuteScalarAsync() is string stored &&
                OpenOrNull(stored, ICloudCredentialsWhat, deviceId) is { } opened)
                sameAccount = string.Equals(ReadCredentials(opened)?.AppleId, credentials.AppleId,
                    StringComparison.OrdinalIgnoreCase);
        }

        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO lfhub.device_icloud (device_id, credentials_sealed, endpoints_sealed, status, status_at)
            VALUES (@id, @c, @e, @s, now())
            ON CONFLICT (device_id) DO UPDATE SET
                credentials_sealed  = excluded.credentials_sealed,
                endpoints_sealed    = excluded.endpoints_sealed,
                status              = excluded.status,
                status_at           = excluded.status_at,
                failing_since       = NULL,
                retry_after         = NULL,
                generation          = nextval('lfhub.device_icloud_generation'),
                notice_sent_at      = NULL,
                last_write_ok_at    = CASE WHEN @same THEN device_icloud.last_write_ok_at END,
                contact_state       = CASE WHEN @same THEN device_icloud.contact_state ELSE '{}' END,
                contact_refs_sealed = CASE WHEN @same THEN device_icloud.contact_refs_sealed END,
                calendar_state      = CASE WHEN @same THEN device_icloud.calendar_state ELSE '{}' END,
                calendar_ref_sealed = CASE WHEN @same THEN device_icloud.calendar_ref_sealed END,
                created_at          = CASE WHEN @same THEN device_icloud.created_at ELSE now() END
            RETURNING generation
            """, conn, tx);
        cmd.Parameters.AddWithValue("id", deviceId);
        cmd.Parameters.AddWithValue("c", _box.Seal(new JsonObject
        {
            ["appleId"] = credentials.AppleId,
            ["appPassword"] = credentials.AppPassword,
        }.ToJsonString()));
        cmd.Parameters.AddWithValue("e", _box.Seal(new JsonObject
        {
            ["addressBook"] = endpoints.AddressBook.AbsoluteUri,
        }.ToJsonString()));
        cmd.Parameters.AddWithValue("s", ICloudStatus.Pending);
        cmd.Parameters.AddWithValue("same", sameAccount);
        long generation;
        try
        {
            generation = (long)(await cmd.ExecuteScalarAsync())!;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return null;
        }
        await tx.CommitAsync();
        return generation;
    }

    /// <summary>
    /// Records the outcome of a write with the credentials of <paramref name="generation"/>; false,
    /// and nothing changes, when credentials were set or removed since.
    /// </summary>
    public async Task<bool> RecordICloudStatusAsync(Guid deviceId, long generation, string status, bool wrote)
    {
        await using var cmd = _ds.CreateCommand(
            """
            UPDATE lfhub.device_icloud SET
                status           = @s,
                status_at        = now(),
                last_write_ok_at = CASE WHEN @w THEN now() ELSE last_write_ok_at END,
                failing_since    = CASE WHEN @s = @ok THEN NULL ELSE coalesce(failing_since, now()) END
            WHERE device_id = @id AND generation = @g
            """);
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("w", wrote);
        cmd.Parameters.AddWithValue("ok", ICloudStatus.Ok);
        cmd.Parameters.AddWithValue("id", deviceId);
        cmd.Parameters.AddWithValue("g", generation);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>
    /// The device's iCloud state, or null when it has no credentials. A device whose stored
    /// credentials do not open under the master key is <see cref="ICloudStatus.NeedsPassword"/>;
    /// the check opens no string of them. Stored state of another shape reads as none.
    /// </summary>
    public async Task<ICloudAccountStatus?> ICloudStatusAsync(Guid deviceId)
    {
        await using var cmd = _ds.CreateCommand(
            "SELECT credentials_sealed, status, status_at, last_write_ok_at, failing_since, contact_state::text, " +
            "calendar_state::text FROM lfhub.device_icloud WHERE device_id = @id");
        cmd.Parameters.AddWithValue("id", deviceId);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        return new ICloudAccountStatus(
            SealedOpens(r.GetString(0), ICloudCredentialsWhat, deviceId) ? r.GetString(1) : ICloudStatus.NeedsPassword,
            r.IsDBNull(2) ? null : r.GetDateTime(2),
            r.IsDBNull(3) ? null : r.GetDateTime(3),
            r.IsDBNull(4) ? null : r.GetDateTime(4),
            ReadCards(r.GetString(5)),
            ReadCalendar(r.GetString(6)));
    }

    /// <summary>
    /// The device's iCloud credentials, addresses and generation, or null when it has none or
    /// they do not open under the master key.
    /// </summary>
    public async Task<ICloudAccount?> ICloudAccountAsync(Guid deviceId)
    {
        await using var cmd = _ds.CreateCommand(
            "SELECT credentials_sealed, endpoints_sealed, generation, status, contact_state::text, contact_refs_sealed, notice_sent_at, " +
            "calendar_state::text, calendar_ref_sealed FROM lfhub.device_icloud WHERE device_id = @id");
        cmd.Parameters.AddWithValue("id", deviceId);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        if (OpenOrNull(r.GetString(0), ICloudCredentialsWhat, deviceId) is not { } opened ||
            ReadCredentials(opened) is not { } credentials)
            return null;
        ICloudEndpoints? endpoints = null;
        if (!r.IsDBNull(1) && OpenOrNull(r.GetString(1), "iCloud addresses", deviceId) is { } openedEndpoints &&
            JsonNode.Parse(openedEndpoints)?["addressBook"]?.GetValue<string>() is { } book &&
            Uri.TryCreate(book, UriKind.Absolute, out var bookUri))
            endpoints = new ICloudEndpoints(bookUri);
        var refs = !r.IsDBNull(5) && OpenOrNull(r.GetString(5), "iCloud card addresses", deviceId) is { } openedRefs
            ? ReadRefs(openedRefs)
            : [];
        var calendarRef = !r.IsDBNull(8) && OpenOrNull(r.GetString(8), "iCloud calendar addresses", deviceId) is { } openedCalendar
            ? ReadCalendarRef(openedCalendar)
            : null;
        return new ICloudAccount(credentials, endpoints, r.GetInt64(2), r.GetString(3), ReadCards(r.GetString(4)), refs,
            r.IsDBNull(6) ? null : r.GetDateTime(6), ReadCalendar(r.GetString(7)), calendarRef);
    }

    /// <summary>
    /// Records the calendar's state and where the calendar and the event are, with the
    /// credentials of <paramref name="generation"/>, and the time of a write when
    /// <paramref name="wrote"/>. The status and the cards are left as they are. False, and
    /// nothing changes, when credentials were set or removed since.
    /// </summary>
    public async Task<bool> SaveICloudCalendarAsync(Guid deviceId, long generation, ICloudCalendarState? state,
        ICloudCalendarRef calendarRef, bool wrote)
    {
        var stateJson = state is null ? "{}" : JsonSerializer.Serialize(state, StoredJsonContext.Default.ICloudCalendarState);
        var refJson = JsonSerializer.Serialize(calendarRef, StoredJsonContext.Default.ICloudCalendarRef);
        await using var cmd = _ds.CreateCommand(
            """
            UPDATE lfhub.device_icloud SET
                calendar_state      = @state::jsonb,
                calendar_ref_sealed = @ref,
                last_write_ok_at    = CASE WHEN @w THEN now() ELSE last_write_ok_at END
            WHERE device_id = @id AND generation = @g
            """);
        cmd.Parameters.AddWithValue("state", stateJson);
        cmd.Parameters.AddWithValue("ref", _box.Seal(refJson));
        cmd.Parameters.AddWithValue("w", wrote);
        cmd.Parameters.AddWithValue("id", deviceId);
        cmd.Parameters.AddWithValue("g", generation);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>
    /// Records a contact write with the credentials of <paramref name="generation"/>: the status,
    /// each card type's state and where its card is. False, and nothing changes, when
    /// credentials were set or removed since.
    /// </summary>
    public async Task<bool> SaveICloudContactAsync(Guid deviceId, long generation, string status, bool wrote,
        IReadOnlyDictionary<string, ICloudCardState> cards, IReadOnlyDictionary<string, ICloudCardRef> refs)
    {
        var cardsJson = JsonSerializer.Serialize(cards.ToDictionary(), StoredJsonContext.Default.DictionaryStringICloudCardState);
        var refsJson = JsonSerializer.Serialize(refs.ToDictionary(), StoredJsonContext.Default.DictionaryStringICloudCardRef);
        await using var cmd = _ds.CreateCommand(
            """
            UPDATE lfhub.device_icloud SET
                status              = @s,
                status_at           = now(),
                last_write_ok_at    = CASE WHEN @w THEN now() ELSE last_write_ok_at END,
                failing_since       = CASE WHEN @s = @ok THEN NULL ELSE coalesce(failing_since, now()) END,
                contact_state       = @cards::jsonb,
                contact_refs_sealed = @refs
            WHERE device_id = @id AND generation = @g
            """);
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.AddWithValue("w", wrote);
        cmd.Parameters.AddWithValue("ok", ICloudStatus.Ok);
        cmd.Parameters.AddWithValue("cards", cardsJson);
        cmd.Parameters.AddWithValue("refs", _box.Seal(refsJson));
        cmd.Parameters.AddWithValue("id", deviceId);
        cmd.Parameters.AddWithValue("g", generation);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>
    /// Sets the status <see cref="ICloudStatus.Unauthorized"/> for the credentials of
    /// <paramref name="generation"/>; true only when it was not already, so one refusal is reported once.
    /// </summary>
    public async Task<bool> MarkICloudUnauthorizedAsync(Guid deviceId, long generation)
    {
        await using var cmd = _ds.CreateCommand(
            """
            UPDATE lfhub.device_icloud SET
                status        = @s,
                status_at     = now(),
                failing_since = coalesce(failing_since, now())
            WHERE device_id = @id AND generation = @g AND status <> @s
            """);
        cmd.Parameters.AddWithValue("s", ICloudStatus.Unauthorized);
        cmd.Parameters.AddWithValue("id", deviceId);
        cmd.Parameters.AddWithValue("g", generation);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Removes the device's iCloud credentials and all state; false when it had none.</summary>
    public async Task<bool> DeleteICloudAsync(Guid deviceId)
    {
        await using var cmd = _ds.CreateCommand("DELETE FROM lfhub.device_icloud WHERE device_id = @id");
        cmd.Parameters.AddWithValue("id", deviceId);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    private static ICloudCredentials? ReadCredentials(string json) =>
        JsonNode.Parse(json) is JsonObject o &&
        o["appleId"] is JsonValue id && id.TryGetValue<string>(out var appleId) &&
        o["appPassword"] is JsonValue pw && pw.TryGetValue<string>(out var password)
            ? new ICloudCredentials(appleId, password)
            : null;

    /// <summary>Records that the device was told Apple refused the credentials of <paramref name="generation"/>.</summary>
    public async Task<bool> MarkICloudNoticeSentAsync(Guid deviceId, long generation)
    {
        await using var cmd = _ds.CreateCommand(
            "UPDATE lfhub.device_icloud SET notice_sent_at = now() WHERE device_id = @id AND generation = @g");
        cmd.Parameters.AddWithValue("id", deviceId);
        cmd.Parameters.AddWithValue("g", generation);
        return await cmd.ExecuteNonQueryAsync() == 1;
    }

    private static Dictionary<string, ICloudCardRef> ReadRefs(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, StoredJsonContext.Default.DictionaryStringICloudCardRef)?
                .Where(c => c.Value is { Href.Length: > 0, Uid: not null })
                .ToDictionary(c => c.Key, c => c.Value) ?? [];
        }
        catch (JsonException)
        {
            return new Dictionary<string, ICloudCardRef>();
        }
    }

    private static Dictionary<string, ICloudCardState> ReadCards(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, StoredJsonContext.Default.DictionaryStringICloudCardState)?
                .Where(c => c.Value?.State is not null)
                .ToDictionary(c => c.Key, c => c.Value) ?? [];
        }
        catch (JsonException)
        {
            return new Dictionary<string, ICloudCardState>();
        }
    }

    private static ICloudCalendarRef? ReadCalendarRef(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, StoredJsonContext.Default.ICloudCalendarRef);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ICloudCalendarState? ReadCalendar(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, StoredJsonContext.Default.ICloudCalendarState) is { State: not null } calendar
                ? calendar
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
