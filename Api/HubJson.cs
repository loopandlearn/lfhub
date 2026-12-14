using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LFHub.Db;
using LFHub.Engine.Alarms;
using Microsoft.AspNetCore.Mvc;

namespace LFHub.Api;

public sealed record StatusResponse(string Status);
public sealed record StatusDetailsResponse(string Status, List<string> Problems, bool Standby, int Streams, int Connected,
    int Fresh);
public sealed record InviteResponse(string Code, DateTime ExpiresAt);
public sealed record ModeTokenResponse(string Token);
public sealed record ModeReportResponse(string? ModeId, bool Known, string Effective, DateTime? ReportedAt,
    DateTime? ReceivedAt, DateTime? Since, bool Applied);

public sealed record JoinableDevice(Guid Id, string Name, string Role, DateTime CreatedAt, DateTime? LastSeenAt,
    string? AppVersion);
public sealed record JoinableDevicesResponse(string? PatientName, IEnumerable<JoinableDevice> Devices);

public sealed record MeHub(string Version, int Api, string[] Features, string? Channel);
public sealed record MeActiveAlarm(Guid AlarmId, string Title, DateTime FiredAt, DateTime LastPushAt,
    string? LastPushStatus, DateTime? DeliveredAt);
public sealed record MeMode(string? Id, bool Known, string Effective, DateTime? ReportedAt, DateTime? ReceivedAt,
    DateTime? Since);
public sealed record MeLiveActivity(bool Registered, bool PushToStartRegistered, DateTime? RenewBy, bool RenewalFailed,
    DateTime? LastPushAt, string? LastPushStatus);
public sealed record MeDevice(
    Guid Id,
    string Name,
    string Role,
    JsonObject Settings,
    bool ApnsConfigured,
    bool ApnsKeyShared,
    string? ApnsEnvironment,
    DateTime? LastPushAt,
    string? LastPushStatus,
    DateTime? LastPushOkAt,
    DateTime? PushFailingSince,
    bool AlarmsReceived,
    int AlarmCount,
    bool? LastAlarmPushOk,
    IReadOnlyList<Guid> DisabledAlarmIds,
    MeActiveAlarm? ActiveAlarm,
    MeMode Mode,
    MeLiveActivity LiveActivity);
public sealed record MePatient(Guid Id, string Name, string? NightscoutHost, bool Dexcom, bool Followed, bool HasData,
    int SourceRevision);
public sealed record MeLive(bool Connected, DateTime? LastReadingAt, int StaleAfterSeconds);
public sealed record MeResponse(MeHub Hub, MeDevice Device, MePatient Patient, MeLive Live, DateTime ServerTime);

public sealed record DeviceListEntry(Guid Id, string Name, DateTime CreatedAt, DateTime? LastSeenAt, string? AppVersion,
    DateTime? LastPushOkAt, DateTime? PushFailingSince, string Role, bool Current);
public sealed record DeviceListResponse(IEnumerable<DeviceListEntry> Devices);

public sealed record SourceDexcom(string Username, string Password, string Server);
public sealed record SourceResponse(string? NightscoutUrl, string? Token, SourceDexcom? Dexcom);

public static class HubJson
{
    /// <summary>
    /// Serializes the API's requests and responses with <see cref="HubJsonContext"/> alone, so
    /// a type it does not hold fails the same way under JIT as in the native build.
    /// </summary>
    public static IServiceCollection AddHubJson(this IServiceCollection services) =>
        services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.TypeInfoResolverChain.Clear();
            o.SerializerOptions.TypeInfoResolverChain.Add(HubJsonContext.Default);
        });
}

/// The types the API reads and writes, generated at build time, in ASP.NET Core's web defaults.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ClaimRequest))]
[JsonSerializable(typeof(ClaimResponse))]
[JsonSerializable(typeof(SetupTokenRequest))]
[JsonSerializable(typeof(JoinRequest))]
[JsonSerializable(typeof(InviteCodeRequest))]
[JsonSerializable(typeof(RoleRequest))]
[JsonSerializable(typeof(ApnsRequest))]
[JsonSerializable(typeof(SourceRequest))]
[JsonSerializable(typeof(TestAlarmRequest))]
[JsonSerializable(typeof(LiveActivityRequest))]
[JsonSerializable(typeof(ModeReportRequest))]
[JsonSerializable(typeof(ModeTokenResponse))]
[JsonSerializable(typeof(ModeReportResponse))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(StatusResponse))]
[JsonSerializable(typeof(StatusDetailsResponse))]
[JsonSerializable(typeof(InviteResponse))]
[JsonSerializable(typeof(JoinableDevicesResponse))]
[JsonSerializable(typeof(MeResponse))]
[JsonSerializable(typeof(DeviceListResponse))]
[JsonSerializable(typeof(SourceResponse))]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(ActiveAlarm))]
[JsonSerializable(typeof(DateTime))]
internal sealed partial class HubJsonContext : JsonSerializerContext;

/// The alarm engine's state and the hub-disabled alarm ids, stored as System.Text.Json's defaults write them.
[JsonSerializable(typeof(AlarmState))]
[JsonSerializable(typeof(List<Guid>))]
internal sealed partial class StoredJsonContext : JsonSerializerContext;
