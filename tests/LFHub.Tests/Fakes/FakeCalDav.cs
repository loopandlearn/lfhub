using System.Net;
using System.Security;
using System.Text;

namespace LFHub.Tests.Fakes;

/// <summary>
/// iCloud's CalDAV in memory, as the calendar writer sees it: discovery of the calendar home
/// (PROPFIND of the root and the principal), a depth-1 PROPFIND of the home listing its
/// calendars, and PUT and DELETE of events. A PUT answers 201 whether or not it writes over an
/// event, as iCloud does. Requests to any other host go to <see cref="Inner"/>.
/// </summary>
internal sealed class FakeCalDav(HttpMessageHandler inner) : HttpMessageHandler
{
    public const string Principal = "/8172634509/principal/";
    public static readonly Uri Home = new("https://p42-caldav.icloud.com/8172634509/calendars/");

    public HttpMessageHandler Inner { get; } = inner;

    public sealed class Calendar
    {
        public required string Name { get; set; }
        public bool Writable { get; set; } = true;
        public string[] Components { get; set; } = ["VEVENT"];
        public bool IsCalendar { get; set; } = true;
    }

    /// Calendars by their path below the home (ending in '/').
    public Dictionary<string, Calendar> Calendars { get; } = [];

    /// Events by their full path.
    public Dictionary<string, string> Events { get; } = [];

    public sealed record Seen(string Method, string Path, string? Depth, string? Body);

    public List<Seen> Requests { get; } = [];

    /// Answers a request in place of the server when it returns a status.
    public Func<HttpRequestMessage, HttpStatusCode?>? Fail { get; set; }

    /// Seconds to send as Retry-After with a failure.
    public int? RetryAfter { get; set; }

    private readonly Lock _sync = new();

    public static bool IsCalDav(Uri uri) => uri.Host is "caldav.icloud.com" or "p42-caldav.icloud.com";

    public int Count(string method) => Requests.Count(r => r.Method == method);

    public static string EventPath(string calendar, Guid device) => $"{Home.AbsolutePath}{calendar}lfhub-{device:D}.ics";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        if (!IsCalDav(uri))
            return await new HttpMessageInvoker(Inner, disposeHandler: false).SendAsync(request, ct);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        lock (_sync)
        {
            Requests.Add(new Seen(request.Method.Method, uri.AbsolutePath,
                request.Headers.TryGetValues("Depth", out var depth) ? depth.Single() : null, body));
            if (Fail?.Invoke(request) is { } failed)
            {
                var failure = new HttpResponseMessage(failed);
                if (RetryAfter is { } seconds)
                    failure.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
                return failure;
            }
            return Answer(request.Method.Method, uri, body);
        }
    }

    private HttpResponseMessage Answer(string method, Uri uri, string? body)
    {
        var path = uri.AbsolutePath;
        switch (method)
        {
            case "PROPFIND" when path == "/":
                return Xml($"<A:response><A:href>/</A:href><A:propstat><A:prop><A:current-user-principal><A:href>{Principal}</A:href>" +
                           "</A:current-user-principal></A:prop><A:status>HTTP/1.1 200 OK</A:status></A:propstat></A:response>");
            case "PROPFIND" when path == Principal && body!.Contains("calendar-home-set", StringComparison.Ordinal):
                return Xml($"<A:response><A:href>{Principal}</A:href><A:propstat><A:prop><C:calendar-home-set><A:href>{Home}</A:href>" +
                           "</C:calendar-home-set></A:prop><A:status>HTTP/1.1 200 OK</A:status></A:propstat></A:response>");
            case "PROPFIND" when path == Home.AbsolutePath:
                return Xml(Listing());
            case "PUT":
                {
                    if (!Calendars.ContainsKey(CalendarOf(path))) return new HttpResponseMessage(HttpStatusCode.NotFound);
                    Events[path] = body!;
                    return new HttpResponseMessage(HttpStatusCode.Created);
                }
            case "DELETE":
                return new HttpResponseMessage(Events.Remove(path) ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static string CalendarOf(string eventPath)
    {
        var below = eventPath.StartsWith(Home.AbsolutePath, StringComparison.Ordinal) ? eventPath[Home.AbsolutePath.Length..] : "";
        var slash = below.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? "" : below[..(slash + 1)];
    }

    private string Listing()
    {
        var xml = new StringBuilder(
            $"<A:response><A:href>{Home.AbsolutePath}</A:href><A:propstat><A:prop><A:resourcetype><A:collection/></A:resourcetype></A:prop>" +
            "<A:status>HTTP/1.1 200 OK</A:status></A:propstat><A:propstat><A:prop><A:displayname/></A:prop>" +
            "<A:status>HTTP/1.1 404 Not Found</A:status></A:propstat></A:response>");
        foreach (var (name, calendar) in Calendars)
        {
            var type = calendar.IsCalendar ? "<A:collection/><C:calendar/>" : "<A:collection/><D:schedule-inbox xmlns:D=\"urn:ietf:params:xml:ns:caldav\"/>";
            var comps = string.Concat(calendar.Components.Select(c => $"<C:comp name=\"{c}\"/>"));
            var privileges = calendar.Writable
                ? "<A:privilege><A:read/></A:privilege><A:privilege><A:write/></A:privilege>"
                : "<A:privilege><A:read/></A:privilege>";
            xml.Append($"<A:response><A:href>{Home.AbsolutePath}{name}</A:href><A:propstat><A:prop>" +
                       $"<A:displayname>{SecurityElement.Escape(calendar.Name)}</A:displayname><A:resourcetype>{type}</A:resourcetype>" +
                       $"<C:supported-calendar-component-set>{comps}</C:supported-calendar-component-set>" +
                       $"<A:current-user-privilege-set>{privileges}</A:current-user-privilege-set>" +
                       "</A:prop><A:status>HTTP/1.1 200 OK</A:status></A:propstat></A:response>");
        }
        return xml.ToString();
    }

    private static HttpResponseMessage Xml(string responses) => new(HttpStatusCode.MultiStatus)
    {
        Content = new StringContent(
            $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><A:multistatus xmlns:A=\"DAV:\" xmlns:C=\"urn:ietf:params:xml:ns:caldav\">{responses}</A:multistatus>",
            Encoding.UTF8, "text/xml"),
    };
}
