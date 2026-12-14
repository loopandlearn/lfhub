using System.Net;
using LFHub.ICloud;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.ICloud;

/// CardDAV and CalDAV discovery against a fake iCloud, and the rule for where the credentials may go.
public class ICloudDavClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ICloudCredentials Credentials = new(FakeICloud.AppleId, FakeICloud.Password);

    private static (ICloudDavClient Client, FakeICloud ICloud) Client(Action<FakeICloud>? setUp = null)
    {
        var icloud = new FakeICloud();
        setUp?.Invoke(icloud);
        return (new ICloudDavClient(icloud) { RequestTimeLimit = TimeSpan.FromMilliseconds(300) }, icloud);
    }

    [Theory]
    [InlineData("https://contacts.icloud.com/", true)]
    [InlineData("https://p42-contacts.icloud.com:443/8172634509/carddavhome/", true)]
    [InlineData("https://P42-CALDAV.ICLOUD.COM/x/", true)]
    [InlineData("http://contacts.icloud.com/", false)]
    [InlineData("https://contacts.icloud.com:8443/", false)]
    [InlineData("https://icloud.com/", false)]
    [InlineData("https://evilicloud.com/", false)]
    [InlineData("https://contacts.icloud.com.evil.org/", false)]
    [InlineData("https://contacts.icloud.com@evil.org/", false)]
    [InlineData("https://user:pw@contacts.icloud.com/", false)]
    [InlineData("https://contacts.icloud.com./", false)]
    [InlineData("ftp://contacts.icloud.com/", false)]
    [InlineData("https://caldav.icloud.com/", true)]
    [InlineData("https://p7-caldav.icloud.com/", true)]
    [InlineData("https://gateway.icloud.com/", false)]
    [InlineData("https://www.icloud.com/", false)]
    [InlineData("https://p42x-contacts.icloud.com/", false)]
    [InlineData("https://p1234-contacts.icloud.com/", false)]
    [InlineData("https://evil.contacts.icloud.com/", false)]
    [InlineData("https://x.icloud.com:443@evil.org/", false)]
    [InlineData("https://contacts.icloud.com:443@evil.org/", false)]
    [InlineData("https://evil.org%2f.contacts.icloud.com/", false)]
    [InlineData("https://evil.org/%2f%2fcontacts.icloud.com/", false)]
    [InlineData("https://contacts.icloud.c\u043em/", false)]
    [InlineData("https://xn--contacts-icloud-com.evil.org/", false)]
    public void IsAllowed_OnlyHttpsOnPort443ToICloudsContactsAndCalendarHosts(string uri, bool allowed) =>
        Assert.Equal(allowed, Uri.TryCreate(System.Text.RegularExpressions.Regex.Unescape(uri), UriKind.Absolute, out var parsed) &&
                              ICloudDavClient.IsAllowed(parsed));

    /// A host written with lookalike or full-width characters is allowed only when it maps to the real host.
    [Theory]
    [InlineData("https://contacts.\uff49cloud.com/")]
    [InlineData("https://contacts\uff0eicloud\uff0ecom/")]
    [InlineData("https://CONTACTS.ICLOUD.COM/")]
    [InlineData("https://contacts.icl\u043eud.com/")]
    [InlineData("https://contacts.icloud.com\u3002evil.org/")]
    public void IsAllowed_AnInternationalisedHostOnlyAsTheRealOne(string uri)
    {
        if (!Uri.TryCreate(System.Text.RegularExpressions.Regex.Unescape(uri), UriKind.Absolute, out var parsed)) return;
        if (ICloudDavClient.IsAllowed(parsed))
            Assert.Equal("contacts.icloud.com", parsed.IdnHost);
    }

    /// Redirect targets as a server could write them, resolved against the address that answered.
    [Theory]
    [InlineData("\\/evil.org/x")]
    [InlineData("//evil.org/x")]
    [InlineData("/\\evil.org/x")]
    [InlineData("https:evil.org/x")]
    [InlineData("https://evil.org\\@contacts.icloud.com/")]
    [InlineData("https://contacts.icloud.com\\@evil.org/")]
    public void IsAllowed_RefusesRedirectTargetsThatLeaveICloud(string location)
    {
        var target = System.Text.RegularExpressions.Regex.Unescape(location);
        if (!Uri.TryCreate(ICloudDavClient.ContactsRoot, target, out var resolved)) return;
        Assert.True(!ICloudDavClient.IsAllowed(resolved) || resolved.IdnHost == "contacts.icloud.com",
            $"{target} resolved to {resolved}");
    }

    [Fact]
    public async Task DiscoverAddressBook_FollowsThePrincipalToTheHomeSetsCardCollection()
    {
        var (client, icloud) = Client();
        var found = await client.DiscoverAddressBookAsync(Credentials, Ct);

        Assert.Equal(DavOutcome.Ok, found.Outcome);
        Assert.Equal($"https://{FakeICloud.ContactsHost}/{FakeICloud.AccountId}/carddavhome/card/", found.Home!.AbsoluteUri);
        Assert.Collection(icloud.Requests,
            r => Assert.Equal("https://contacts.icloud.com/", r.Uri.AbsoluteUri),
            r => Assert.Equal($"https://contacts.icloud.com/{FakeICloud.AccountId}/principal/", r.Uri.AbsoluteUri));
        Assert.All(icloud.Requests, r =>
        {
            Assert.Equal("PROPFIND", r.Method);
            Assert.Equal("0", r.Depth);
            Assert.Equal(FakeICloud.Basic(FakeICloud.AppleId, FakeICloud.Password), r.Authorization);
        });
    }

    [Fact]
    public async Task DiscoverCalendarHome_FollowsThePrincipalToTheHomeSet()
    {
        var (client, icloud) = Client();
        var found = await client.DiscoverCalendarHomeAsync(Credentials, Ct);

        Assert.Equal(DavOutcome.Ok, found.Outcome);
        Assert.Equal($"https://{FakeICloud.CalendarHost}/{FakeICloud.AccountId}/calendars/", found.Home!.AbsoluteUri);
        Assert.Equal(["caldav.icloud.com", "caldav.icloud.com"], icloud.Requests.Select(r => r.Uri.Host));
    }

    [Fact]
    public async Task Discover_AWrongPasswordIsUnauthorized()
    {
        var (client, icloud) = Client(i => i.AcceptedPassword = "zzzz-zzzz-zzzz-zzzz");
        var found = await client.DiscoverAddressBookAsync(Credentials, Ct);
        Assert.Equal(DavOutcome.Unauthorized, found.Outcome);
        Assert.Null(found.Home);
        Assert.Single(icloud.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently, "https://evil.example.org/")]
    [InlineData(HttpStatusCode.TemporaryRedirect, "https://contacts.icloud.com.evil.org/")]
    [InlineData(HttpStatusCode.PermanentRedirect, "http://p42-contacts.icloud.com/")]
    [InlineData(HttpStatusCode.Found, "//evil.example.org/")]
    public async Task Discover_ARedirectOutsideICloudIsRefusedBeforeAnythingIsSentThere(HttpStatusCode status, string location)
    {
        var (client, icloud) = Client(i => i.RootRedirect = (status, location));
        var found = await client.DiscoverAddressBookAsync(Credentials, Ct);

        Assert.Equal(DavOutcome.Unexpected, found.Outcome);
        Assert.Equal("https://contacts.icloud.com/", Assert.Single(icloud.Requests).Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Discover_ARedirectWithinICloudIsFollowedWithTheSameRequest()
    {
        var (client, icloud) = Client(i => i.RootRedirect = (HttpStatusCode.TemporaryRedirect, $"https://{FakeICloud.ContactsHost}/"));
        var found = await client.DiscoverAddressBookAsync(Credentials, Ct);

        Assert.Equal(DavOutcome.Ok, found.Outcome);
        Assert.Equal(["contacts.icloud.com", FakeICloud.ContactsHost, FakeICloud.ContactsHost], icloud.Requests.Select(r => r.Uri.Host));
        Assert.Equal(icloud.Requests[0].Body, icloud.Requests[1].Body);
        Assert.Equal("PROPFIND", icloud.Requests[1].Method);
    }

    [Fact]
    public async Task Discover_ARedirectOnThePrincipalHopIsCheckedToo()
    {
        var (client, icloud) = Client(i => i.PrincipalRedirect = (HttpStatusCode.TemporaryRedirect, "https://evil.example.org/1/principal/"));
        Assert.Equal(DavOutcome.Unexpected, (await client.DiscoverAddressBookAsync(Credentials, Ct)).Outcome);
        Assert.All(icloud.Requests, r => Assert.Equal("contacts.icloud.com", r.Uri.Host));

        (client, icloud) = Client(i => i.PrincipalRedirect =
            (HttpStatusCode.PermanentRedirect, $"https://{FakeICloud.ContactsHost}/{FakeICloud.AccountId}/principal/"));
        Assert.Equal(DavOutcome.Ok, (await client.DiscoverAddressBookAsync(Credentials, Ct)).Outcome);
        Assert.Equal(["contacts.icloud.com", "contacts.icloud.com", FakeICloud.ContactsHost], icloud.Requests.Select(r => r.Uri.Host));
    }

    [Fact]
    public async Task Discover_A303IsNotFollowed()
    {
        var (client, icloud) = Client(i => i.RootRedirect = (HttpStatusCode.SeeOther, $"https://{FakeICloud.ContactsHost}/"));
        var found = await client.DiscoverAddressBookAsync(Credentials, Ct);
        Assert.Equal(DavOutcome.Unexpected, found.Outcome);
        Assert.Single(icloud.Requests);
    }

    [Fact]
    public async Task Discover_RedirectsAreFollowedAFewTimesAtMost()
    {
        var (client, icloud) = Client(i => i.RootRedirect = (HttpStatusCode.Found, "/"));
        var found = await client.DiscoverAddressBookAsync(Credentials, Ct);
        Assert.Equal(DavOutcome.Unexpected, found.Outcome);
        Assert.Equal(4, icloud.Requests.Count);
    }

    [Theory]
    [InlineData("https://evil.example.org/8172634509/carddavhome/")]
    [InlineData("http://p42-contacts.icloud.com/8172634509/carddavhome/")]
    [InlineData("https://p42-contacts.icloud.com:444/8172634509/carddavhome/")]
    public async Task Discover_AHomeSetOutsideICloudIsRefused(string href)
    {
        var (client, icloud) = Client(i => i.HomeHref = href);
        var found = await client.DiscoverAddressBookAsync(Credentials, Ct);
        Assert.Equal(DavOutcome.Unexpected, found.Outcome);
        Assert.Null(found.Home);
        Assert.All(icloud.Requests, r => Assert.Equal("contacts.icloud.com", r.Uri.Host));
    }

    [Fact]
    public async Task Discover_APrincipalOutsideICloudIsRefused()
    {
        var (client, icloud) = Client(i => i.RootBody =
            "<m:multistatus xmlns:m=\"DAV:\"><m:response><m:href>/</m:href><m:propstat><m:prop><m:current-user-principal>" +
            "<m:href>https://evil.example.org/1/principal/</m:href></m:current-user-principal></m:prop>" +
            "<m:status>HTTP/1.1 200 OK</m:status></m:propstat></m:response></m:multistatus>");
        var found = await client.DiscoverAddressBookAsync(Credentials, Ct);
        Assert.Equal(DavOutcome.Unexpected, found.Outcome);
        Assert.Single(icloud.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, DavOutcome.Unreachable)]
    [InlineData(HttpStatusCode.TooManyRequests, DavOutcome.Unreachable)]
    [InlineData(HttpStatusCode.Forbidden, DavOutcome.Unexpected)]
    [InlineData(HttpStatusCode.OK, DavOutcome.Unexpected)]
    public async Task Discover_OtherAnswersAreNotOk(HttpStatusCode status, DavOutcome outcome)
    {
        var (client, _) = Client(i => i.AnswerAll = status);
        var found = await client.DiscoverAddressBookAsync(Credentials, Ct);
        Assert.Equal(outcome, found.Outcome);
        Assert.Contains(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), found.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Discover_NoAnswerInTimeIsUnreachable()
    {
        var (client, _) = Client(i => i.Hang = true);
        var found = await client.DiscoverAddressBookAsync(Credentials, Ct);
        Assert.Equal(DavOutcome.Unreachable, found.Outcome);
    }

    [Fact]
    public async Task Discover_IsBoundedAsAWholeAsWellAsPerRequest()
    {
        var icloud = new FakeICloud { Hang = true };
        var client = new ICloudDavClient(icloud)
        {
            RequestTimeLimit = TimeSpan.FromMinutes(5),
            DiscoveryTimeLimit = TimeSpan.FromMilliseconds(300),
        };
        var found = await client.DiscoverCalendarHomeAsync(Credentials, Ct);
        Assert.Equal(DavOutcome.Unreachable, found.Outcome);
    }

    [Theory]
    [InlineData("<!DOCTYPE m [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><m:multistatus xmlns:m=\"DAV:\">&x;</m:multistatus>")]
    [InlineData("<m:multistatus xmlns:m=\"DAV:\"><m:response>")]
    [InlineData("<m:multistatus xmlns:m=\"DAV:\"/>")]
    [InlineData("<m:multistatus xmlns:m=\"urn:other\"><m:current-user-principal><m:href>/1/principal/</m:href></m:current-user-principal></m:multistatus>")]
    public async Task Discover_AnAnswerWithoutAPrincipalOrThatIsNotPlainXmlIsUnexpected(string body)
    {
        var (client, icloud) = Client(i => i.RootBody = body);
        var found = await client.DiscoverAddressBookAsync(Credentials, Ct);
        Assert.Equal(DavOutcome.Unexpected, found.Outcome);
        Assert.Single(icloud.Requests);
    }

    [Fact]
    public async Task Discover_TakesThePropertyOnlyFromASuccessfulPropstat()
    {
        const string NotFound =
            "<m:propstat><m:prop><m:current-user-principal><m:href>/9/principal/</m:href></m:current-user-principal></m:prop>" +
            "<m:status>HTTP/1.1 404 Not Found</m:status></m:propstat>";
        var found200 =
            $"<m:propstat><m:prop><m:current-user-principal><m:href>/{FakeICloud.AccountId}/principal/</m:href></m:current-user-principal></m:prop>" +
            "<m:status>HTTP/1.1 200 OK</m:status></m:propstat>";

        var (client, icloud) = Client(i => i.RootBody = $"<m:multistatus xmlns:m=\"DAV:\"><m:response><m:href>/</m:href>{NotFound}</m:response></m:multistatus>");
        Assert.Equal(DavOutcome.Unexpected, (await client.DiscoverAddressBookAsync(Credentials, Ct)).Outcome);
        Assert.Single(icloud.Requests);

        (client, icloud) = Client(i => i.RootBody = $"<m:multistatus xmlns:m=\"DAV:\"><m:response><m:href>/</m:href>{NotFound}{found200}</m:response></m:multistatus>");
        Assert.Equal(DavOutcome.Ok, (await client.DiscoverAddressBookAsync(Credentials, Ct)).Outcome);
        Assert.Equal($"/{FakeICloud.AccountId}/principal/", icloud.Requests[1].Uri.AbsolutePath);
    }

    [Fact]
    public async Task Discover_ATooLargeAnswerIsUnexpected()
    {
        var (client, _) = Client(i => i.RootBody = "<m:multistatus xmlns:m=\"DAV:\">" + new string(' ', 300 * 1024) + "</m:multistatus>");
        var found = await client.DiscoverAddressBookAsync(Credentials, Ct);
        Assert.Equal(DavOutcome.Unexpected, found.Outcome);
    }

    [Fact]
    public async Task Discover_ProblemsCarryNoCredentialsOrAddresses()
    {
        var problems = new List<string?>();
        foreach (var setUp in new Action<FakeICloud>[]
                 {
                     i => i.AcceptedPassword = "zzzz-zzzz-zzzz-zzzz",
                     i => i.RootRedirect = (HttpStatusCode.MovedPermanently, "https://evil.example.org/"),
                     i => i.HomeHref = "https://evil.example.org/8172634509/carddavhome/",
                     i => i.AnswerAll = HttpStatusCode.ServiceUnavailable,
                     i => i.Hang = true,
                 })
        {
            var (client, _) = Client(setUp);
            problems.Add((await client.DiscoverAddressBookAsync(Credentials, Ct)).Problem);
        }
        Assert.All(problems, p =>
        {
            Assert.NotNull(p);
            Assert.DoesNotContain(FakeICloud.AppleId, p, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(FakeICloud.Password, p, StringComparison.Ordinal);
            Assert.DoesNotContain(FakeICloud.AccountId, p, StringComparison.Ordinal);
            Assert.DoesNotContain("evil", p, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Discovery_ToStringCarriesNoAddress()
    {
        var (client, _) = Client();
        var found = await client.DiscoverAddressBookAsync(Credentials, Ct);
        Assert.NotNull(found.Home);
        Assert.DoesNotContain(FakeICloud.AccountId, $"{found}", StringComparison.Ordinal);
        Assert.DoesNotContain("icloud", $"{found}", StringComparison.Ordinal);
    }

    [Fact]
    public void Credentials_ToStringCarriesNeither()
    {
        var text = $"{Credentials}";
        Assert.DoesNotContain(FakeICloud.AppleId, text, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeICloud.Password, text, StringComparison.Ordinal);
    }
}
