using System.Reflection;

namespace LFHub.Api;

/// <summary>
/// What this hub tells the app about itself in <c>GET /v1/me</c>, and what it needs from the
/// app. Within API version 1 changes are additive: the app and the hub each use a feature only
/// once the other side has reported it.
/// </summary>
public static class HubInfo
{
    public const int Api = 1;

    /// <summary>The hub's version, from the assembly (without the build metadata).</summary>
    public static readonly string Version =
        (typeof(HubInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0")
        .Split('+')[0];

    /// <summary>
    /// The image tag the hub was published under: <c>latest</c> (built from <c>main</c>) or
    /// <c>dev</c> (built from <c>dev</c>); null for a build of its own.
    /// </summary>
    public static readonly string? Channel =
        typeof(HubInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "Channel")?.Value;

    /// <summary>Features this hub provides.</summary>
    public static readonly string[] Features = ["receipts", "speak", "bundle", "latestBg", "devices", "roles", "invites", "sourceRevision", "sharedApnsKey", JointSnooze];

    /// <summary>The app posts a delivery receipt for every alarm push (<c>POST /v1/receipt/{token}</c>).</summary>
    public const string Receipts = "receipts";

    /// <summary>The app's notification service extension speaks the hub's Speak BG pushes.</summary>
    public const string Speak = "speak";

    /// <summary>
    /// Joint alarms: the hub reads an alarm's <c>joint</c> flag, snoozes the joint alarms of a type for
    /// everyone (<c>/v1/device/alarm/{id}/jointsnooze</c>) and reports the joint snoozes in <c>/v1/me</c>.
    /// </summary>
    public const string JointSnooze = "jointSnooze";

    /// <summary>Features an app must report before the hub turns its alarms on.</summary>
    public static readonly string[] RequiredAppFeatures = [Receipts];
}
