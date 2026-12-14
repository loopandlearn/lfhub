using System.Net;
using System.Text;
using LFHub.ICloud;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.ICloud;

/// <summary>The DAV client's card requests: where they may go and how answers are read.</summary>
public class CardDavClientTests
{
    private static readonly ICloudCredentials Credentials = new(FakeICloud.AppleId, FakeICloud.Password);
    private static readonly Uri Book = FakeCardDav.Book;

    [Theory]
    [InlineData("https://p42-contacts.icloud.com/8172634509/carddavhome/card/a.vcf", true)]
    [InlineData("https://p42-contacts.icloud.com/8172634509/carddavhome/card/sub/a.vcf", true)]
    [InlineData("https://p42-contacts.icloud.com/8172634509/carddavhome/card/", false)]
    [InlineData("https://p42-contacts.icloud.com/8172634509/carddavhome/a.vcf", false)]
    [InlineData("https://p42-contacts.icloud.com/8172634509/carddavhome/card/../x.vcf", false)]
    [InlineData("https://p42-contacts.icloud.com/8172634509/carddavhome/card/%2e%2e/x.vcf", false)]
    [InlineData("https://p43-contacts.icloud.com/8172634509/carddavhome/card/a.vcf", false)]
    [InlineData("http://p42-contacts.icloud.com/8172634509/carddavhome/card/a.vcf", false)]
    [InlineData("https://p42-contacts.icloud.com/8172634509/carddavhome/card/a.vcf?x=1", false)]
    [InlineData("https://evil.org/8172634509/carddavhome/card/a.vcf", false)]
    public void Cards_MustLieInTheBook(string uri, bool allowed) =>
        Assert.Equal(allowed, ICloudDavClient.IsInBook(new Uri(uri), Book));

    private sealed class Answer(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage MultiStatus(string responses) => new(HttpStatusCode.MultiStatus)
    {
        Content = new StringContent($"""<?xml version="1.0"?><d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:carddav">{responses}</d:multistatus>""", Encoding.UTF8, "application/xml"),
    };

    private static string Response(string href, string card, string status = "HTTP/1.1 200 OK") =>
        $"<d:response><d:href>{href}</d:href><d:propstat><d:prop><d:getetag>\"e1\"</d:getetag><c:address-data>{System.Security.SecurityElement.Escape(card)}</c:address-data></d:prop><d:status>{status}</d:status></d:propstat></d:response>";

    [Fact]
    public async Task Listing_KeepsOnlyTheNamedCards_WhetherICloudSendsWholeCardsOrJustTheNames()
    {
        var names = "BEGIN:VCARD\r\nUID:B\r\nN:;LoopFollow - BG;;;\r\nFN:LoopFollow - BG\r\nEND:VCARD\r\n";
        using var dav = new ICloudDavClient(new Answer(_ => MultiStatus(
            Response(Book.AbsolutePath + "a.vcf", FakeCardDav.LoopFollowCard("A", "LoopFollow - BG")) +
            Response(Book.AbsolutePath + "b.vcf", names) +
            Response(Book.AbsolutePath + "c.vcf", FakeCardDav.LoopFollowCard("C", "Mum")))));

        var listing = await dav.ListCardsAsync(Book, ["LoopFollow - BG"], Credentials, CancellationToken.None);

        Assert.Equal(DavOutcome.Ok, listing.Outcome);
        Assert.Equal(["A", "B"], listing.Hits.Select(h => h.Uid));
        Assert.Equal("\"e1\"", listing.Hits[0].ETag);
        Assert.Equal(new Uri(Book, "a.vcf"), listing.Hits[0].Href);
    }

    [Fact]
    public async Task Listing_WithACardWhoseDataIsNotThere_Fails_AfterAskingForWholeCards()
    {
        var handler = new Answer(_ => MultiStatus(
            Response(Book.AbsolutePath + "a.vcf", FakeCardDav.LoopFollowCard("A", "LoopFollow - BG")) +
            Response(Book.AbsolutePath + "d.vcf", FakeCardDav.LoopFollowCard("D", "LoopFollow - BG"), "HTTP/1.1 404 Not Found")));
        using var dav = new ICloudDavClient(handler);

        var listing = await dav.ListCardsAsync(Book, ["LoopFollow - BG"], Credentials, CancellationToken.None);

        Assert.Equal(DavOutcome.Unexpected, listing.Outcome);
        Assert.Empty(listing.Hits);
        Assert.Equal(2, handler.Requests);
    }

    [Theory]
    [InlineData("https://evil.org/x.vcf")]
    [InlineData("/8172634509/other/x.vcf")]
    [InlineData("//evil.org/8172634509/carddavhome/card/x.vcf")]
    public async Task Listing_NamingACardOutsideTheBook_Fails(string href)
    {
        using var dav = new ICloudDavClient(new Answer(_ => MultiStatus(Response(href, FakeCardDav.LoopFollowCard("A", "LoopFollow - BG")))));
        var listing = await dav.ListCardsAsync(Book, ["LoopFollow - BG"], Credentials, CancellationToken.None);
        Assert.Equal(DavOutcome.Unexpected, listing.Outcome);
        Assert.Empty(listing.Hits);
    }

    [Fact]
    public async Task Listing_WithoutAMultistatus_Fails()
    {
        using var dav = new ICloudDavClient(new Answer(_ => new HttpResponseMessage(HttpStatusCode.MultiStatus)
        {
            Content = new StringContent("<?xml version=\"1.0\"?><other/>"),
        }));
        Assert.Equal(DavOutcome.Unexpected, (await dav.ListCardsAsync(Book, ["x - BG"], Credentials, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Listing_WithADtd_Fails()
    {
        using var dav = new ICloudDavClient(new Answer(_ => new HttpResponseMessage(HttpStatusCode.MultiStatus)
        {
            Content = new StringContent("<?xml version=\"1.0\"?><!DOCTYPE d [<!ENTITY x \"y\">]><d:multistatus xmlns:d=\"DAV:\">&x;</d:multistatus>"),
        }));
        Assert.Equal(DavOutcome.Unexpected, (await dav.ListCardsAsync(Book, ["x - BG"], Credentials, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Listing_LargerThanTheCap_Fails()
    {
        using var dav = new ICloudDavClient(new Answer(_ =>
        {
            var response = MultiStatus("");
            response.Content.Headers.ContentLength = ICloudDavClient.MaxListingBytes + 1;
            return response;
        }));
        var listing = await dav.ListCardsAsync(Book, ["x - BG"], Credentials, CancellationToken.None);
        Assert.Equal(DavOutcome.Unexpected, listing.Outcome);
        Assert.Equal("the listing is too large", listing.Problem);
    }

    [Fact]
    public async Task RetryAfter_IsReadAndCappedAtAnHour()
    {
        using var dav = new ICloudDavClient(new Answer(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromHours(5));
            return response;
        }));
        var reply = await dav.GetCardAsync(new Uri(Book, "a.vcf"), Book, Credentials, CancellationToken.None);
        Assert.Equal((DavOutcome.Unreachable, 429, TimeSpan.FromHours(1)), (reply.Outcome, reply.Status, reply.RetryAfter));
    }

    [Fact]
    public async Task ACardOutsideTheBook_IsNeverRequested()
    {
        var handler = new Answer(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var dav = new ICloudDavClient(handler);
        var outside = new Uri("https://p42-contacts.icloud.com/8172634509/carddavhome/other.vcf");
        Assert.Equal(DavOutcome.Unexpected, (await dav.DeleteCardAsync(outside, Book, "\"e\"", Credentials, CancellationToken.None)).Outcome);
        Assert.Equal(DavOutcome.Unexpected, (await dav.PutCardAsync(outside, Book, "x", null, true, Credentials, CancellationToken.None)).Outcome);
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task ARedirect_IsNotFollowedForACard()
    {
        var handler = new Answer(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri("https://evil.org/a.vcf");
            return response;
        });
        using var dav = new ICloudDavClient(handler);
        var reply = await dav.GetCardAsync(new Uri(Book, "a.vcf"), Book, Credentials, CancellationToken.None);
        Assert.Equal(DavOutcome.Unexpected, reply.Outcome);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public void Replies_PrintNoCard() =>
        Assert.DoesNotContain("VCARD", new DavReply(DavOutcome.Ok, 200, "\"e\"", "BEGIN:VCARD").ToString());

    [Theory]
    [InlineData("REPORT")]
    [InlineData("GET")]
    public async Task ABodyThatStalls_EndsAsUnreachable_AndTheAnswerIsTornDown(string method)
    {
        using var fake = new FakeCardDav { StallBodyAfter = 120 };
        fake.Add("a.vcf", FakeCardDav.LoopFollowCard("A", "LoopFollow - BG"));
        using var dav = new ICloudDavClient(fake)
        {
            ListingTimeLimit = TimeSpan.FromMilliseconds(200),
            CardTimeLimit = TimeSpan.FromMilliseconds(200),
        };

        async Task<DavOutcome> Call() => method == "REPORT"
            ? (await dav.ListCardsAsync(Book, ["LoopFollow - BG"], Credentials, CancellationToken.None)).Outcome
            : (await dav.GetCardAsync(new Uri(Book, "a.vcf"), Book, Credentials, CancellationToken.None)).Outcome;

        Assert.Equal(DavOutcome.Unreachable, await Call().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(1, fake.StalledBodiesDisposed);
    }

    [Theory]
    [InlineData("HTTP/1.1 507 Insufficient Storage", null)]
    [InlineData(null, "HTTP/1.1 507 Insufficient Storage")]
    [InlineData("HTTP/1.1 404 Not Found", null)]
    public async Task AListingThatReportsAFailure_Fails(string? extra, string? book)
    {
        using var fake = new FakeCardDav { ExtraResponseStatus = extra };
        if (book is not null) fake.BookStatus = book;
        fake.Add("a.vcf", FakeCardDav.LoopFollowCard("A", "LoopFollow - BG"));
        using var dav = new ICloudDavClient(fake);

        var listing = await dav.ListCardsAsync(Book, ["LoopFollow - BG"], Credentials, CancellationToken.None);

        Assert.Equal(DavOutcome.Unexpected, listing.Outcome);
        Assert.Empty(listing.Hits);
    }

    [Fact]
    public async Task TheBooksOwnResponse_WithoutItsProperties_IsNoFailure()
    {
        using var fake = new FakeCardDav { BookStatus = "HTTP/1.1 404 Not Found" };
        fake.Add("a.vcf", FakeCardDav.LoopFollowCard("A", "LoopFollow - BG"));
        using var dav = new ICloudDavClient(fake);

        var listing = await dav.ListCardsAsync(Book, ["LoopFollow - BG"], Credentials, CancellationToken.None);

        Assert.Equal(DavOutcome.Ok, listing.Outcome);
        Assert.Single(listing.Hits);
    }

    [Fact]
    public async Task AWholeListing_TellsWhichCardsAreLoopFollows()
    {
        using var fake = new FakeCardDav();
        fake.Add("a.vcf", FakeCardDav.LoopFollowCard("A", "LoopFollow - BG"));
        fake.Add("b.vcf", FakeCardDav.LoopFollowCard("B", "LoopFollow - BG").Replace("END:VCARD", "EMAIL:x@example.org\r\nEND:VCARD"));
        using var dav = new ICloudDavClient(fake);

        var whole = await dav.ListCardsAsync(Book, ["LoopFollow - BG"], Credentials, CancellationToken.None, whole: true);
        var names = await dav.ListCardsAsync(Book, ["LoopFollow - BG"], Credentials, CancellationToken.None);

        Assert.Equal([true, false], whole.Hits.OrderBy(h => h.Href.AbsoluteUri).Select(h => h.OwnCard));
        Assert.All(names.Hits, h => Assert.Null(h.OwnCard));
    }
}
