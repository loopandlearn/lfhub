using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace LFHub.ICloud;

/// <summary>A calendar in the account's calendar home.</summary>
/// <param name="Name">Its displayname; null when it has none.</param>
/// <param name="Writable">The account may write to it and add to it (DAV write, bind or all).</param>
/// <param name="Events">It takes events (VEVENT), or names no components it takes.</param>
public sealed record CalendarInfo(Uri Href, string? Name, bool Writable, bool Events)
{
    /// Leaves out the address and the name.
    public override string ToString() => $"CalendarInfo {{ Writable = {Writable}, Events = {Events} }}";
}

/// <summary>The calendars in the account's calendar home.</summary>
/// <param name="Status">iCloud's status when it refused the listing or answered otherwise than 207; 0 otherwise.</param>
public sealed record CalendarListing(DavOutcome Outcome, IReadOnlyList<CalendarInfo> Calendars, int Status = 0,
    TimeSpan? RetryAfter = null, string? Problem = null)
{
    public override string ToString() => $"CalendarListing {{ Outcome = {Outcome}, Calendars = {Calendars.Count}, Problem = {Problem} }}";
}

public sealed partial class ICloudDavClient
{
    /// The largest calendar listing read: a few hundred bytes per calendar.
    private const int MaxCalendarListingBytes = 1024 * 1024;

    private const string CalendarType = "text/calendar";

    /// <summary>
    /// The calendars directly in <paramref name="home"/> (PROPFIND, depth 1) with their names,
    /// whether the account may write to them and whether they take events. A listing that is
    /// not a well-formed multistatus, is cut short, reports a failure or names a calendar
    /// outside the home is a failure, never an empty result.
    /// </summary>
    public async Task<CalendarListing> ListCalendarsAsync(Uri home, ICloudCredentials credentials, CancellationToken ct)
    {
        if (!IsAllowed(home)) return new CalendarListing(DavOutcome.Unexpected, [], Problem: "an address outside iCloud was refused");
        var body =
            $"""<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="{Dav}" xmlns:c="{CalDav}"><d:prop><d:displayname/><d:resourcetype/><c:supported-calendar-component-set/><d:current-user-privilege-set/></d:prop></d:propfind>""";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CardTimeLimit);
        using var request = Request(new HttpMethod("PROPFIND"), home, credentials);
        request.Content = new StringContent(body, Encoding.UTF8, "application/xml");
        request.Headers.Add("Depth", "1");
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            await using var teardown = timeout.Token.Register(response.Dispose);
            if (Failure(response) is { } failed)
                return new CalendarListing(failed.Outcome, [], failed.Status, failed.RetryAfter, failed.Problem);
            if (response.StatusCode != HttpStatusCode.MultiStatus)
                return new CalendarListing(DavOutcome.Unexpected, [], (int)response.StatusCode,
                    Problem: $"PROPFIND answered {(int)response.StatusCode}");
            if (await ReadLimitedAsync(response.Content, MaxCalendarListingBytes, timeout.Token) is not { } bytes)
                return new CalendarListing(DavOutcome.Unexpected, [], Problem: "the listing is too large");
            var (calendars, problem) = ReadCalendars(bytes, home);
            return problem is null
                ? new CalendarListing(DavOutcome.Ok, calendars)
                : new CalendarListing(DavOutcome.Unexpected, [], Problem: problem);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested &&
                                   ex is OperationCanceledException or ObjectDisposedException or IOException or HttpRequestException)
        {
            return new CalendarListing(DavOutcome.Unreachable, [], Problem: "no answer in time");
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is ObjectDisposedException or IOException or HttpRequestException)
        {
            // The answer was torn down because the caller gave up.
            throw new OperationCanceledException(ct);
        }
        catch (HttpRequestException)
        {
            return new CalendarListing(DavOutcome.Unreachable, [], Problem: "iCloud could not be reached");
        }
        catch (IOException)
        {
            return new CalendarListing(DavOutcome.Unreachable, [], Problem: "the connection to iCloud failed");
        }
    }

    /// The calendars of a multistatus listing of the home, or the problem with it.
    internal static (List<CalendarInfo> Calendars, string? Problem) ReadCalendars(byte[] xml, Uri home)
    {
        XDocument document;
        try
        {
            var settings = XmlSettings.Clone();
            settings.MaxCharactersInDocument = MaxCalendarListingBytes;
            using var reader = XmlReader.Create(new MemoryStream(xml), settings);
            document = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return ([], "the listing is not valid XML");
        }
        XNamespace d = Dav, c = CalDav;
        if (document.Root?.Name != d + "multistatus") return ([], "the listing is not a multistatus");

        var calendars = new List<CalendarInfo>();
        foreach (var response in document.Root.Elements(d + "response"))
        {
            var responseStatus = response.Element(d + "status")?.Value;
            if (responseStatus is not null && !IsSuccess(responseStatus)) return ([], Incomplete);
            if (response.Elements(d + "propstat").Any(p => p.Element(d + "status")?.Value.Trim()
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, "507", ..]))
                return ([], Incomplete);
            if (response.Element(d + "href")?.Value.Trim() is not { Length: > 0 } hrefText ||
                !Uri.TryCreate(home, hrefText, out var href))
                continue;
            if (Uri.Compare(href, home, UriComponents.HttpRequestUrl, UriFormat.UriEscaped, StringComparison.Ordinal) == 0)
                continue;
            if (!IsInBook(href, home)) return ([], "the listing names a calendar outside the calendar home");

            var props = response.Elements(d + "propstat")
                .Where(p => IsSuccess(p.Element(d + "status")?.Value))
                .SelectMany(p => p.Elements(d + "prop").Elements())
                .ToList();
            if (props.FirstOrDefault(p => p.Name == d + "resourcetype") is not { } type ||
                type.Element(c + "calendar") is null)
                continue;
            var name = props.FirstOrDefault(p => p.Name == d + "displayname")?.Value;
            var components = props.FirstOrDefault(p => p.Name == c + "supported-calendar-component-set");
            var events = components is null || components.Elements(c + "comp")
                .Any(comp => string.Equals((string?)comp.Attribute("name"), "VEVENT", StringComparison.OrdinalIgnoreCase));
            var writable = props.FirstOrDefault(p => p.Name == d + "current-user-privilege-set") is { } privileges &&
                           privileges.Elements(d + "privilege").Elements()
                               .Any(p => p.Name == d + "write" || p.Name == d + "bind" || p.Name == d + "all");
            calendars.Add(new CalendarInfo(EndWithSlash(href), name, writable, events));
        }
        return (calendars, null);
    }

    /// <summary>Writes the event at <paramref name="href"/>, which lies in <paramref name="calendar"/>, whatever is there.</summary>
    public Task<DavReply> PutEventAsync(Uri href, Uri calendar, string ics, ICloudCredentials credentials, CancellationToken ct) =>
        ResourceRequestAsync(HttpMethod.Put, href, calendar, credentials, ics, CalendarType, null, false, ct);

    /// <summary>Removes the event at <paramref name="href"/>, which lies in <paramref name="calendar"/>.</summary>
    public Task<DavReply> DeleteEventAsync(Uri href, Uri calendar, ICloudCredentials credentials, CancellationToken ct) =>
        ResourceRequestAsync(HttpMethod.Delete, href, calendar, credentials, null, CalendarType, null, false, ct);
}
