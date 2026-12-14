using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;

namespace LFHub.ICloud;

/// <summary>An Apple ID and an app-specific password for it.</summary>
public sealed record ICloudCredentials(string AppleId, string AppPassword)
{
    /// Leaves out both values, so a logged record carries neither.
    public override string ToString() => "ICloudCredentials { }";
}

public enum DavOutcome
{
    Ok,
    /// iCloud answered 401: the Apple ID or the app-specific password is not accepted.
    Unauthorized,
    /// No answer in time, a transport error, 429 or 5xx.
    Unreachable,
    /// Any other answer, an answer without the expected address, or an address outside iCloud.
    Unexpected,
}

/// <param name="Home">The address the discovery found; set only when <paramref name="Outcome"/> is Ok.</param>
/// <param name="Problem">What went wrong, for the log: a fixed text with a status code at most.</param>
public sealed record DavDiscovery(DavOutcome Outcome, Uri? Home = null, string? Problem = null)
{
    /// Leaves out the address, which carries the account's id.
    public override string ToString() => $"DavDiscovery {{ Outcome = {Outcome}, Problem = {Problem} }}";
}

/// <summary>
/// CardDAV and CalDAV against iCloud with Basic auth (Apple ID and app-specific password).
/// It speaks only https on port 443 to iCloud's contacts and calendar hosts
/// (<see cref="IsAllowed"/>): every address, whether a starting point, a redirect's Location
/// or an href in an answer, is checked before a request carrying the credentials goes to it.
/// Redirects (301, 302, 307, 308) are followed by hand, a few at most, with the same request;
/// a 303 asks for a GET, which a PROPFIND cannot become, so it is not followed. Answers are
/// read up to a size limit and parsed with DTDs prohibited.
/// </summary>
public sealed partial class ICloudDavClient : IDisposable
{
    public static readonly Uri ContactsRoot = new("https://contacts.icloud.com/");
    public static readonly Uri CalendarRoot = new("https://caldav.icloud.com/");

    /// How long one request to iCloud may take.
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    /// How long a whole discovery may take, redirects included.
    public static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromSeconds(10);

    private const string Dav = "DAV:";
    private const string CardDav = "urn:ietf:params:xml:ns:carddav";
    private const string CalDav = "urn:ietf:params:xml:ns:caldav";
    private const int MaxRedirects = 3;
    private const int MaxDiscoveryBytes = 256 * 1024;

    private static readonly XmlReaderSettings XmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        MaxCharactersInDocument = MaxDiscoveryBytes,
    };

    private readonly HttpClient _http;

    /// How long one request may take; tests set it shorter than <see cref="RequestTimeout"/>.
    internal TimeSpan RequestTimeLimit { get; init; } = RequestTimeout;

    /// How long a discovery may take; tests set it shorter than <see cref="DiscoveryTimeout"/>.
    internal TimeSpan DiscoveryTimeLimit { get; init; } = DiscoveryTimeout;

    public ICloudDavClient(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LFHub", LFHub.Api.HubInfo.Version));
    }

    public void Dispose() => _http.Dispose();

    /// <summary>The handler for iCloud: no automatic redirects and no cookies.</summary>
    public static SocketsHttpHandler Handler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = RequestTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
    };

    /// <summary>
    /// Whether the credentials may be sent to <paramref name="uri"/>: https on port 443, without
    /// user info, to contacts.icloud.com, caldav.icloud.com or an account's partition of them
    /// (pNN-contacts.icloud.com, pNN-caldav.icloud.com), the hosts discovery leads to.
    /// </summary>
    public static bool IsAllowed(Uri uri) =>
        uri.IsAbsoluteUri &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Port == 443 &&
        uri.UserInfo.Length == 0 &&
        ICloudHost().IsMatch(uri.IdnHost);

    [System.Text.RegularExpressions.GeneratedRegex(@"^(p[0-9]{1,3}-)?(contacts|caldav)\.icloud\.com\z",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ICloudHost();

    /// <summary>
    /// The account's address book (<c>&lt;addressbook-home-set&gt;card/</c>), found from
    /// contacts.icloud.com through the current user's principal.
    /// </summary>
    public async Task<DavDiscovery> DiscoverAddressBookAsync(ICloudCredentials credentials, CancellationToken ct)
    {
        var home = await DiscoverHomeAsync(ContactsRoot, CardDav, "addressbook-home-set", credentials, ct);
        if (home.Home is not { } homeUri) return home;
        // iCloud keeps an account's one address book as the collection card/ in its home set.
        var book = new Uri(EndWithSlash(homeUri), "card/");
        return IsAllowed(book) ? home with { Home = book } : new DavDiscovery(DavOutcome.Unexpected, Problem: "address book outside iCloud");
    }

    /// <summary>The account's calendar home, found from caldav.icloud.com through the current user's principal.</summary>
    public async Task<DavDiscovery> DiscoverCalendarHomeAsync(ICloudCredentials credentials, CancellationToken ct)
    {
        var home = await DiscoverHomeAsync(CalendarRoot, CalDav, "calendar-home-set", credentials, ct);
        return home.Home is { } homeUri ? home with { Home = EndWithSlash(homeUri) } : home;
    }

    private async Task<DavDiscovery> DiscoverHomeAsync(Uri root, string homeNamespace, string homeName,
        ICloudCredentials credentials, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(DiscoveryTimeLimit);
        try
        {
            var principal = await PropfindHrefAsync(root, Dav, "current-user-principal", credentials, deadline.Token);
            if (principal.Home is not { } principalUri) return principal;
            return await PropfindHrefAsync(principalUri, homeNamespace, homeName, credentials, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DavDiscovery(DavOutcome.Unreachable, Problem: "no answer in time");
        }
    }

    /// PROPFIND (depth 0) of one property whose value is an href, resolved against the
    /// address that answered.
    private async Task<DavDiscovery> PropfindHrefAsync(Uri uri, string propNamespace, string propName,
        ICloudCredentials credentials, CancellationToken ct)
    {
        var body =
            $"""<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="{Dav}" xmlns:p="{propNamespace}"><d:prop><p:{propName}/></d:prop></d:propfind>""";
        var (outcome, answer) = await SendAsync(new HttpMethod("PROPFIND"), uri, body, credentials, ct);
        if (outcome is not null) return outcome;
        if (answer!.Status != HttpStatusCode.MultiStatus)
            return new DavDiscovery(DavOutcome.Unexpected, Problem: $"PROPFIND answered {(int)answer.Status}");

        string? href;
        try
        {
            href = FindHref(answer.Body, propNamespace, propName);
        }
        catch (XmlException)
        {
            return new DavDiscovery(DavOutcome.Unexpected, Problem: "the answer is not valid XML");
        }
        if (string.IsNullOrEmpty(href) || !Uri.TryCreate(answer.Uri, href, out var resolved))
            return new DavDiscovery(DavOutcome.Unexpected, Problem: $"no {propName} in the answer");
        return IsAllowed(resolved)
            ? new DavDiscovery(DavOutcome.Ok, resolved)
            : new DavDiscovery(DavOutcome.Unexpected, Problem: $"{propName} outside iCloud");
    }

    private sealed record DavAnswer(HttpStatusCode Status, Uri Uri, byte[] Body);

    /// <summary>
    /// Sends one request with the credentials, following redirects to allowed addresses only.
    /// Either a failed outcome or the answer, its body read up to the size limit.
    /// </summary>
    private async Task<(DavDiscovery? Failed, DavAnswer? Answer)> SendAsync(HttpMethod method, Uri uri, string body,
        ICloudCredentials credentials, CancellationToken ct)
    {
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.AppleId}:{credentials.AppPassword}"));
        for (var hop = 0; ; hop++)
        {
            if (!IsAllowed(uri))
                return (new DavDiscovery(DavOutcome.Unexpected, Problem: "an address outside iCloud was refused"), null);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeLimit);
            using var request = new HttpRequestMessage(method, uri)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/xml"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Headers.Add("Depth", "0");
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                await using var teardown = timeout.Token.Register(response.Dispose);
                var status = response.StatusCode;
                if (status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect
                    or HttpStatusCode.PermanentRedirect)
                {
                    if (hop >= MaxRedirects || response.Headers.Location is not { } location ||
                        !Uri.TryCreate(uri, location, out var next))
                        return (new DavDiscovery(DavOutcome.Unexpected, Problem: $"redirect ({(int)status}) not followed"), null);
                    uri = next;
                    continue;
                }
                if (status == HttpStatusCode.Unauthorized)
                    return (new DavDiscovery(DavOutcome.Unauthorized, Problem: "iCloud answered 401"), null);
                if (status == HttpStatusCode.TooManyRequests || (int)status >= 500)
                    return (new DavDiscovery(DavOutcome.Unreachable, Problem: $"iCloud answered {(int)status}"), null);
                if (await ReadLimitedAsync(response.Content, MaxDiscoveryBytes, timeout.Token) is not { } bytes)
                    return (new DavDiscovery(DavOutcome.Unexpected, Problem: "the answer is too large"), null);
                return (null, new DavAnswer(status, uri, bytes));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested &&
                                       ex is OperationCanceledException or ObjectDisposedException or IOException or HttpRequestException)
            {
                return (new DavDiscovery(DavOutcome.Unreachable, Problem: "no answer in time"), null);
            }
            catch (Exception ex) when (ct.IsCancellationRequested && ex is ObjectDisposedException or IOException or HttpRequestException)
            {
                // The answer was torn down because the caller gave up.
                throw new OperationCanceledException(ct);
            }
            catch (HttpRequestException)
            {
                return (new DavDiscovery(DavOutcome.Unreachable, Problem: "iCloud could not be reached"), null);
            }
            catch (IOException)
            {
                return (new DavDiscovery(DavOutcome.Unreachable, Problem: "the connection to iCloud failed"), null);
            }
        }
    }

    /// The body, or null when it is larger than <paramref name="limit"/> bytes.
    private static async Task<byte[]?> ReadLimitedAsync(HttpContent content, int limit, CancellationToken ct)
    {
        if (content.Headers.ContentLength > limit) return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > limit) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// The text of the first DAV href in the element named (<paramref name="ns"/>,
    /// <paramref name="localName"/>), matched by namespace URI and local name, inside the first
    /// propstat whose status is 2xx. A property iCloud reports in a 404 propstat is not taken.
    /// </summary>
    internal static string? FindHref(byte[] xml, string ns, string localName)
    {
        using var reader = XmlReader.Create(new MemoryStream(xml), XmlSettings);
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.IsEmptyElement ||
                reader.LocalName != "propstat" || reader.NamespaceURI != Dav)
                continue;
            string? href = null;
            string? status = null;
            using (var propstat = reader.ReadSubtree())
            {
                propstat.Read();
                while (!propstat.EOF)
                {
                    if (propstat.NodeType == XmlNodeType.Element && propstat.NamespaceURI == Dav &&
                        propstat.LocalName == "status")
                        status = propstat.ReadElementContentAsString();
                    else if (propstat.NodeType == XmlNodeType.Element && !propstat.IsEmptyElement &&
                             propstat.LocalName == localName && propstat.NamespaceURI == ns)
                        href ??= FirstHref(propstat);
                    else
                        propstat.Read();
                }
            }
            if (href is not null && IsSuccess(status)) return href;
        }
        return null;
    }

    /// The first DAV href inside the element the reader is on; the reader ends on that element's end.
    private static string? FirstHref(XmlReader reader)
    {
        using var element = reader.ReadSubtree();
        while (element.Read())
            if (element.NodeType == XmlNodeType.Element && element.LocalName == "href" && element.NamespaceURI == Dav)
                return element.ReadElementContentAsString().Trim();
        return null;
    }

    /// A DAV status line ("HTTP/1.1 200 OK") with a 2xx code.
    private static bool IsSuccess(string? statusLine) =>
        statusLine?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var code, ..] &&
        code.Length == 3 && code[0] == '2' && int.TryParse(code, out _);

    private static Uri EndWithSlash(Uri uri) =>
        uri.AbsolutePath.EndsWith('/') ? uri : new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;
}
