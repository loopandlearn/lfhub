using System.Text.RegularExpressions;
using LFHub.Db;
using LFHub.Engine;
using LFHub.ICloud;

namespace LFHub.Api;

public sealed record ICloudRequest(string? AppleId, string? AppPassword)
{
    /// Leaves out both values, so a logged request carries neither.
    public override string ToString() => "ICloudRequest { }";
}

public static partial class HubApi
{
    /// The order the app lists its contact cards in.
    private static readonly string[] CardTypes = ["BG", "Trend", "Delta", "IOB"];

    /// <summary>
    /// The device's iCloud account, for the watch-face contact and calendar. The credentials go
    /// in and never come out: no answer and no log line carries the Apple ID, the password or an
    /// iCloud address. Each device sets its own; they stay with the device when a phone takes it
    /// over and are not copied to a new device.
    /// </summary>
    private static void MapICloud(RouteGroupBuilder v1, TimeProvider time)
    {
        // At most five attempts per device in ten minutes and twenty an hour across the hub, so
        // the hub cannot be used to try passwords against Apple, with one device or with many.
        var attempts = new SlidingWindowLimiter<Guid>(5, TimeSpan.FromMinutes(10), time);
        var hubAttempts = new SlidingWindowLimiter<string>(20, TimeSpan.FromHours(1), time);

        // Sets or replaces the credentials once iCloud accepts them. Apple's 401 is a 422 here,
        // since the hub's own 401 tells the app the hub does not know the phone.
        v1.MapPut("/device/icloud", async (ICloudRequest req, HttpContext ctx, HubStore store, ICloudDavClient dav,
            HubEngine engine, ILogger<HubEngine> log, CancellationToken ct) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var appleId = req.AppleId?.Trim() ?? "";
            var password = req.AppPassword?.Trim() ?? "";
            if (appleId.Length > 254 || !AppleAccountPattern().IsMatch(appleId))
                return Results.Problem("appleId must be the Apple ID's email address, at most 254 characters",
                    statusCode: 400);
            if (!AppPasswordPattern().IsMatch(password))
                return Results.Problem("appPassword must be an app-specific password: 16 letters, with or without dashes",
                    statusCode: 400);
            // Both limits count only an attempt that goes on to Apple.
            if (!attempts.CanTake(device.Id))
                return TooManyRequests(ctx, "at most 5 attempts in 10 minutes", 600);
            if (!hubAttempts.CanTake("icloud") || !attempts.TryTake(device.Id) || !hubAttempts.TryTake("icloud"))
                return TooManyRequests(ctx, "at most 20 attempts an hour on this hub", 3600);

            var found = await dav.DiscoverAddressBookAsync(new ICloudCredentials(appleId, password), ct);
            switch (found.Outcome)
            {
                case DavOutcome.Unauthorized:
                    log.LogWarning("iCloud credentials for {Device} not accepted by Apple", device.Id);
                    return Results.Problem("Apple did not accept the Apple ID or app-specific password", statusCode: 422);
                case DavOutcome.Unreachable:
                    log.LogWarning("iCloud credentials for {Device} not checked: {Problem}", device.Id, found.Problem);
                    return Results.Problem("iCloud could not be reached; nothing was stored", statusCode: 502);
                case DavOutcome.Unexpected:
                    log.LogWarning("iCloud credentials for {Device} not checked: {Problem}", device.Id, found.Problem);
                    return Results.Problem("iCloud answered unexpectedly; nothing was stored", statusCode: 502);
            }

            // Cards written for another Apple ID get the stale image before that account is let go.
            // The device may have been removed while iCloud answered.
            var writer = ctx.RequestServices.GetService<ICloudWriter>();
            Task<long?> Set() => store.SetICloudAsync(device.Id, new ICloudCredentials(appleId, password), new ICloudEndpoints(found.Home!));
            var other = writer is not null && await store.ICloudAccountAsync(device.Id) is { } before &&
                        !string.Equals(before.Credentials.AppleId, appleId, StringComparison.OrdinalIgnoreCase);
            var set = other ? await writer!.WriteStaleThenAsync(device.Id, ICloudWriter.StaleWriteLimit, Set) : await Set();
            if (set is null) return Results.Unauthorized();
            log.LogInformation("iCloud credentials set for {Device}", device.Id);
            writer?.Forget(device.Id);
            engine.Kick(device.PatientId);
            return Results.Ok(ICloudStatusOf(await store.ICloudStatusAsync(device.Id), device));
        });

        // Removes the credentials and everything the hub knows about the account, after a last
        // write of stale images to the cards it knows (20 seconds at most, failures ignored), so
        // no old value stays on the watch. The app-specific password itself works until it is
        // revoked at account.apple.com.
        v1.MapDelete("/device/icloud", async (HttpContext ctx, HubStore store, ILogger<HubEngine> log) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            var writer = ctx.RequestServices.GetService<ICloudWriter>();
            var removed = writer is null
                ? await store.DeleteICloudAsync(device.Id)
                : await writer.WriteStaleThenAsync(device.Id, ICloudWriter.StaleWriteLimit, () => store.DeleteICloudAsync(device.Id));
            if (removed)
                log.LogInformation("iCloud credentials removed for {Device}", device.Id);
            return Results.NoContent();
        });

        v1.MapGet("/device/icloud", async (HttpContext ctx, HubStore store) =>
        {
            if (await Authenticate(ctx, store) is not { } device) return Results.Unauthorized();
            return Results.Ok(ICloudStatusOf(await store.ICloudStatusAsync(device.Id), device));
        });
    }

    /// The calendar is <c>off</c> while the device's calendar setting or its app's support for it is off.
    private static ICloudStatusResponse ICloudStatusOf(ICloudAccountStatus? status, Device device) => status is null
        ? new ICloudStatusResponse(false, null, null, null, null, null, null)
        : new ICloudStatusResponse(
            true,
            status.Status,
            status.StatusAt,
            status.LastWriteOkAt,
            status.FailingSince,
            new ICloudContactStatus(status.Cards
                .OrderBy(c => Array.IndexOf(CardTypes, c.Key) is var i and >= 0 ? i : CardTypes.Length)
                .ThenBy(c => c.Key, StringComparer.Ordinal)
                .Select(c => new ICloudCardStatus(c.Key, c.Value.State, c.Value.Matches, c.Value.RemovedDuplicates))
                .ToList()),
            !device.CalendarEnabled || !device.HasFeature(HubInfo.ICloudCalendar)
                ? new ICloudCalendarStatus(ICloudCalendarStates.Off, 0)
                : status.Calendar is { } calendar ? new ICloudCalendarStatus(calendar.State, calendar.Matches) : null);

    private static MeICloud MeICloudOf(ICloudAccountStatus? status) =>
        new(status is not null, status?.Status, status?.LastWriteOkAt);

    /// An email address as an Apple ID: one '@', no spaces, colons or control characters
    /// (Basic auth separates the Apple ID from the password with a colon).
    [GeneratedRegex(@"^[^@\s:\p{C}]+@[^@\s:\p{C}]+\z")]
    private static partial Regex AppleAccountPattern();

    /// An app-specific password: four groups of four letters, with or without dashes between them.
    [GeneratedRegex("^[A-Za-z]{4}-?[A-Za-z]{4}-?[A-Za-z]{4}-?[A-Za-z]{4}\\z")]
    private static partial Regex AppPasswordPattern();
}
