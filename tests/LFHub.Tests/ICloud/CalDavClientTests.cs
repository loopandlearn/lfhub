using System.Net;
using System.Text;
using LFHub.ICloud;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.ICloud;

/// <summary>The calendar listing and the event requests of the iCloud DAV client.</summary>
public sealed class CalDavClientTests
{
    private static readonly ICloudCredentials Credentials = new(FakeICloud.AppleId, FakeICloud.Password);
    private static readonly Uri Home = FakeCalDav.Home;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] Listing(string responses) => Encoding.UTF8.GetBytes(
        $"<?xml version=\"1.0\"?><d:multistatus xmlns:d=\"DAV:\" xmlns:c=\"urn:ietf:params:xml:ns:caldav\">{responses}</d:multistatus>");

    private static string Calendar(string path, string name, string status = "HTTP/1.1 200 OK") =>
        $"<d:response><d:href>{Home.AbsolutePath}{path}</d:href><d:propstat><d:prop><d:displayname>{name}</d:displayname>" +
        "<d:resourcetype><d:collection/><c:calendar/></d:resourcetype><c:supported-calendar-component-set><c:comp name=\"VEVENT\"/>" +
        "</c:supported-calendar-component-set><d:current-user-privilege-set><d:privilege><d:all/></d:privilege></d:current-user-privilege-set>" +
        $"</d:prop><d:status>{status}</d:status></d:propstat></d:response>";

    [Fact]
    public void Listing_ReadsNamesPrivilegesAndComponents()
    {
        var xml = Listing(
            Calendar("a/", "Follow &amp; more") +
            $"<d:response><d:href>{Home.AbsolutePath}b</d:href><d:propstat><d:prop><d:displayname>Read only</d:displayname>" +
            "<d:resourcetype><c:calendar/></d:resourcetype><d:current-user-privilege-set><d:privilege><d:read/></d:privilege>" +
            "</d:current-user-privilege-set></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>" +
            "<d:propstat><d:prop><c:supported-calendar-component-set/></d:prop><d:status>HTTP/1.1 404 Not Found</d:status></d:propstat></d:response>");

        var (calendars, problem) = ICloudDavClient.ReadCalendars(xml, Home);

        Assert.Null(problem);
        Assert.Equal(2, calendars.Count);
        Assert.Equal(new CalendarInfo(new Uri(Home, "a/"), "Follow & more", true, true), calendars[0]);
        // A calendar whose components are not reported is taken to take events; the href gets its slash.
        Assert.Equal(new CalendarInfo(new Uri(Home, "b/"), "Read only", false, true), calendars[1]);
        Assert.DoesNotContain("Follow", calendars[0].ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<d:write/>", true)]
    [InlineData("<d:bind/>", true)]
    [InlineData("<d:all/>", true)]
    [InlineData("<d:write-content/>", false)]
    [InlineData("<d:read/>", false)]
    public void Listing_TakesACalendarAsWritable_WithWriteBindOrAll(string privilege, bool writable)
    {
        var xml = Listing(Calendar("a/", "Follow").Replace("<d:all/>", privilege, StringComparison.Ordinal));

        Assert.Equal(writable, Assert.Single(ICloudDavClient.ReadCalendars(xml, Home).Calendars).Writable);
    }

    [Theory]
    [InlineData("<d:response><d:href>/other/calendars/x/</d:href><d:propstat><d:prop/><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>")]
    [InlineData("<d:response><d:href>https://evil.example.com/8172634509/calendars/x/</d:href></d:response>")]
    [InlineData("<d:response><d:href>/8172634509/calendars/x/</d:href><d:status>HTTP/1.1 403 Forbidden</d:status></d:response>")]
    [InlineData("<d:response><d:href>/8172634509/calendars/x/</d:href><d:propstat><d:prop/><d:status>HTTP/1.1 507 Insufficient Storage</d:status></d:propstat></d:response>")]
    public void Listing_ThatNamesACalendarOutsideTheHome_OrReportsAFailure_IsAFailure(string response)
    {
        var (calendars, problem) = ICloudDavClient.ReadCalendars(Listing(Calendar("a/", "Follow") + response), Home);

        Assert.NotNull(problem);
        Assert.Empty(calendars);
    }

    [Theory]
    [InlineData("<d:multistatus xmlns:d=\"DAV:\">")]
    [InlineData("<html>not dav</html>")]
    [InlineData("<!DOCTYPE x [<!ENTITY e \"e\">]><d:multistatus xmlns:d=\"DAV:\"/>")]
    public void Listing_ThatIsNotAMultistatus_IsAFailure(string body)
    {
        var (_, problem) = ICloudDavClient.ReadCalendars(Encoding.UTF8.GetBytes(body), Home);

        Assert.NotNull(problem);
    }

    [Fact]
    public async Task ListCalendars_AsksForDepth1_AndReportsAFailedAnswer()
    {
        using var dav = new FakeCalDav(new FakeCardDav());
        dav.Calendars["follow/"] = new FakeCalDav.Calendar { Name = "Follow" };
        using var client = new ICloudDavClient(dav);

        var listing = await client.ListCalendarsAsync(Home, Credentials, Ct);
        Assert.Equal(DavOutcome.Ok, listing.Outcome);
        Assert.Equal("Follow", Assert.Single(listing.Calendars).Name);
        Assert.Equal("1", Assert.Single(dav.Requests).Depth);

        dav.Fail = _ => HttpStatusCode.NotFound;
        listing = await client.ListCalendarsAsync(Home, Credentials, Ct);
        Assert.Equal((DavOutcome.Unexpected, 404), (listing.Outcome, listing.Status));

        dav.Fail = _ => HttpStatusCode.Unauthorized;
        Assert.Equal(DavOutcome.Unauthorized, (await client.ListCalendarsAsync(Home, Credentials, Ct)).Outcome);

        Assert.Equal(DavOutcome.Unexpected,
            (await client.ListCalendarsAsync(new Uri("https://example.com/calendars/"), Credentials, Ct)).Outcome);
    }

    [Fact]
    public async Task EventRequests_GoOnlyToAnEventInItsCalendar()
    {
        using var dav = new FakeCalDav(new FakeCardDav());
        dav.Calendars["follow/"] = new FakeCalDav.Calendar { Name = "Follow" };
        using var client = new ICloudDavClient(dav);
        var calendar = new Uri(Home, "follow/");

        var put = await client.PutEventAsync(new Uri(calendar, "e.ics"), calendar, "BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n", Credentials, Ct);
        Assert.True(put.Success);
        Assert.Equal(201, put.Status);

        var outside = await client.PutEventAsync(new Uri(Home, "work/e.ics"), calendar, "x", Credentials, Ct);
        Assert.Equal(DavOutcome.Unexpected, outside.Outcome);
        var climbing = await client.DeleteEventAsync(new Uri(Home.AbsoluteUri + "follow/../work/e.ics", UriKind.Absolute), calendar,
            Credentials, Ct);
        Assert.False(climbing.Success);
        Assert.Single(dav.Requests);

        Assert.True((await client.DeleteEventAsync(new Uri(calendar, "e.ics"), calendar, Credentials, Ct)).Success);
        Assert.Equal(404, (await client.DeleteEventAsync(new Uri(calendar, "e.ics"), calendar, Credentials, Ct)).Status);
    }
}
