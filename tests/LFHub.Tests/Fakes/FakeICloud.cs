using System.Net;
using System.Text;

namespace LFHub.Tests.Fakes;

/// <summary>
/// iCloud's CardDAV and CalDAV discovery as the hub uses it: PROPFIND of the root for the
/// current user's principal, then of the principal for the home set, behind Basic auth. It
/// answers with namespace prefixes of its own, records every request, wherever it goes, and
/// can be set to redirect, answer otherwise or hang.
/// </summary>
internal sealed class FakeICloud : HttpMessageHandler
{
    public const string AppleId = "parent@example.org";
    public const string Password = "abcd-efgh-ijkl-mnop";
    public const string AccountId = "8172634509";
    public const string ContactsHost = "p42-contacts.icloud.com";
    public const string CalendarHost = "p42-caldav.icloud.com";

    public sealed record Seen(string Method, Uri Uri, string? Authorization, string? Depth, string Body);

    private readonly List<Seen> _requests = [];

    public IReadOnlyList<Seen> Requests
    {
        get
        {
            lock (_requests) return [.. _requests];
        }
    }

    /// The password iCloud accepts for <see cref="AppleId"/>; anything else is a 401.
    public string AcceptedPassword { get; set; } = Password;

    /// Set: the root of contacts.icloud.com answers with this redirect.
    public (HttpStatusCode Status, string Location)? RootRedirect { get; set; }

    /// Set: the principal on contacts.icloud.com answers with this redirect.
    public (HttpStatusCode Status, string Location)? PrincipalRedirect { get; set; }

    /// Set: runs as each request to an iCloud host arrives, before it is answered.
    public Func<Task>? OnRequest { get; set; }

    /// Set: the home set's href, as iCloud would write it.
    public string? HomeHref { get; set; }

    /// Set: the root of contacts.icloud.com answers 207 with this body.
    public string? RootBody { get; set; }

    /// Set: every request to an iCloud host is answered with this status and no body.
    public HttpStatusCode? AnswerAll { get; set; }

    /// Requests are held until they are cancelled.
    public bool Hang { get; set; }

    public static string Basic(string appleId, string password) =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{appleId}:{password}"));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        lock (_requests)
            _requests.Add(new Seen(request.Method.Method, uri, request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("Depth", out var depth) ? depth.Single() : null, body));

        if (!uri.Host.EndsWith(".icloud.com", StringComparison.Ordinal))
            return Xml("<x:multistatus xmlns:x=\"DAV:\"/>");
        if (OnRequest is { } onRequest) await onRequest();
        if (Hang) await Task.Delay(Timeout.Infinite, ct);
        if (AnswerAll is { } all) return new HttpResponseMessage(all);
        if (request.Method.Method != "PROPFIND") return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        if (request.Headers.Authorization?.ToString() != Basic(AppleId, AcceptedPassword))
            return new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("<html>Unauthorized for " + AppleId + "</html>", Encoding.UTF8, "text/html"),
            };

        if (uri.AbsolutePath == "/" && uri.Host == "contacts.icloud.com" && RootRedirect is { } redirect)
        {
            var moved = new HttpResponseMessage(redirect.Status);
            moved.Headers.Location = new Uri(redirect.Location, UriKind.RelativeOrAbsolute);
            return moved;
        }

        if (uri.AbsolutePath == "/" && uri.Host == "contacts.icloud.com" && RootBody is { } rootBody)
            return Xml(rootBody);

        var principal = $"/{AccountId}/principal/";
        var contacts = uri.Host is "contacts.icloud.com" or ContactsHost;
        if (uri.AbsolutePath == principal && uri.Host == "contacts.icloud.com" && PrincipalRedirect is { } principalRedirect)
        {
            var moved = new HttpResponseMessage(principalRedirect.Status);
            moved.Headers.Location = new Uri(principalRedirect.Location, UriKind.RelativeOrAbsolute);
            return moved;
        }
        var calendars = uri.Host is "caldav.icloud.com" or CalendarHost;
        if (uri.AbsolutePath == "/")
            return Xml(Response("/", $"<A:current-user-principal><A:href>{principal}</A:href></A:current-user-principal>"));
        if (uri.AbsolutePath == principal && contacts && body.Contains("addressbook-home-set", StringComparison.Ordinal))
            return Xml(Response(principal,
                $"<B:addressbook-home-set xmlns:B=\"urn:ietf:params:xml:ns:carddav\"><A:href>{HomeHref ?? $"https://{ContactsHost}:443/{AccountId}/carddavhome/"}</A:href></B:addressbook-home-set>"));
        if (uri.AbsolutePath == principal && calendars && body.Contains("calendar-home-set", StringComparison.Ordinal))
            return Xml(Response(principal,
                $"<C:calendar-home-set xmlns:C=\"urn:ietf:params:xml:ns:caldav\"><A:href>{HomeHref ?? $"https://{CalendarHost}:443/{AccountId}/calendars/"}</A:href></C:calendar-home-set>"));
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static string Response(string href, string prop) =>
        $"<A:multistatus xmlns:A=\"DAV:\"><A:response><A:href>{href}</A:href><A:propstat><A:prop>{prop}</A:prop>" +
        "<A:status>HTTP/1.1 200 OK</A:status></A:propstat></A:response></A:multistatus>";

    private static HttpResponseMessage Xml(string body) => new(HttpStatusCode.MultiStatus)
    {
        Content = new StringContent(body.StartsWith("<?xml", StringComparison.Ordinal) || body.StartsWith("<!DOCTYPE", StringComparison.Ordinal)
            ? body
            : $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>{body}", Encoding.UTF8, "text/xml"),
    };
}
