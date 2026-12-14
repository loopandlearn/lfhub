using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;

namespace LFHub.ICloud;

/// <summary>
/// iCloud's answer to one card request. <see cref="DavOutcome.Ok"/> means iCloud answered with a
/// status the caller judges (<see cref="Status"/>: 2xx, 404, 412 and so on).
/// </summary>
/// <param name="RetryAfter">iCloud's Retry-After on a 429 or 5xx, at most an hour.</param>
/// <param name="Problem">What went wrong, for the log: a fixed text with a status code at most.</param>
public sealed record DavReply(DavOutcome Outcome, int Status = 0, string? ETag = null, string? Body = null,
    TimeSpan? RetryAfter = null, string? Problem = null)
{
    public bool Success => Outcome == DavOutcome.Ok && Status is >= 200 and < 300;

    /// Leaves out the card and its version.
    public override string ToString() => $"DavReply {{ Outcome = {Outcome}, Status = {Status}, Problem = {Problem} }}";
}

/// <summary>A card in the address book whose name is one of those searched for.</summary>
/// <param name="OwnCard">Whether the card is one LoopFollow or the hub made (<see cref="VCard.IsOwnCard"/>), from a
/// listing of whole cards; null from a listing of the name fields alone.</param>
public sealed record CardHit(Uri Href, string Name, string? ETag, DateTime? LastModified, string? Rev, string? Uid,
    bool? OwnCard = null)
{
    public override string ToString() => "CardHit { }";
}

/// <summary>The address book searched for names: the cards that have one of them.</summary>
/// <param name="Status">iCloud's status when it refused the search (401, 429, 5xx); 0 otherwise.</param>
public sealed record CardListing(DavOutcome Outcome, IReadOnlyList<CardHit> Hits, int Status = 0, TimeSpan? RetryAfter = null,
    string? Problem = null)
{
    public override string ToString() => $"CardListing {{ Outcome = {Outcome}, Hits = {Hits.Count}, Problem = {Problem} }}";
}

public sealed partial class ICloudDavClient
{
    /// How long one card request may take.
    public static readonly TimeSpan CardRequestTimeout = TimeSpan.FromSeconds(15);

    /// How long the search through the whole address book may take.
    public static readonly TimeSpan ListingTimeout = TimeSpan.FromSeconds(40);

    /// The largest card read back; a card is a few kilobytes of name and a photo.
    private const int MaxCardBytes = 1024 * 1024;

    /// The largest address book listing read, should iCloud send whole cards with photos.
    internal const long MaxListingBytes = 64L * 1024 * 1024;

    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);

    internal TimeSpan CardTimeLimit { get; init; } = CardRequestTimeout;
    internal TimeSpan ListingTimeLimit { get; init; } = ListingTimeout;

    /// <summary>
    /// Whether <paramref name="card"/> lies in <paramref name="book"/>: on its host, below its path.
    /// The hub reads, writes and removes only such addresses; the same holds for a calendar in the
    /// calendar home and an event in its calendar.
    /// </summary>
    public static bool IsInBook(Uri card, Uri book) =>
        IsAllowed(card) &&
        string.Equals(card.IdnHost, book.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        card.AbsolutePath.Length > book.AbsolutePath.Length &&
        card.AbsolutePath.StartsWith(book.AbsolutePath, StringComparison.Ordinal) &&
        !card.AbsolutePath[book.AbsolutePath.Length..].Contains("/..", StringComparison.Ordinal) &&
        string.IsNullOrEmpty(card.Query) && string.IsNullOrEmpty(card.Fragment);

    /// <summary>
    /// Searches the address book for cards whose given name (or full name, for a card without
    /// one) is one of <paramref name="names"/>. iCloud filters nothing on the server, so the whole
    /// book is read as a stream and only the matching cards are kept. The search asks for the
    /// name fields alone, and for whole cards when the answer leaves the cards out; a listing that
    /// is cut off, too large, not well-formed or without the cards is a failure, never an empty result.
    /// </summary>
    /// <param name="whole">Ask for whole cards, so each hit tells whether it is <see cref="CardHit.OwnCard"/>.</param>
    public async Task<CardListing> ListCardsAsync(Uri book, IReadOnlyCollection<string> names, ICloudCredentials credentials,
        CancellationToken ct, bool whole = false)
    {
        const string fields = """<c:address-data><c:prop name="UID"/><c:prop name="N"/><c:prop name="FN"/><c:prop name="REV"/></c:address-data>""";
        if (whole) return await ListAsync(book, "<c:address-data/>", true, names, credentials, ct);
        var listing = await ListAsync(book, fields, false, names, credentials, ct);
        return listing.Problem == NoCardData ? await ListAsync(book, "<c:address-data/>", false, names, credentials, ct) : listing;
    }

    private const string NoCardData = "the listing leaves out the cards";
    private const string OutsideBook = "the listing names a card outside the address book";
    private const string Incomplete = "the listing reports a failure";

    private async Task<CardListing> ListAsync(Uri book, string addressData, bool whole, IReadOnlyCollection<string> names,
        ICloudCredentials credentials, CancellationToken ct)
    {
        var body =
            $"""<?xml version="1.0" encoding="utf-8"?><c:addressbook-query xmlns:d="{Dav}" xmlns:c="{CardDav}"><d:prop><d:getetag/><d:getlastmodified/>{addressData}</d:prop></c:addressbook-query>""";
        if (!IsAllowed(book)) return new CardListing(DavOutcome.Unexpected, [], Problem: "an address outside iCloud was refused");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListingTimeLimit);
        using var request = Request(new HttpMethod("REPORT"), book, credentials);
        request.Content = new StringContent(body, Encoding.UTF8, "application/xml");
        request.Headers.Add("Depth", "1");
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            // An answer whose body stalls is torn down when the time is up, whoever is reading it.
            await using var teardown = timeout.Token.Register(response.Dispose);
            if (Failure(response) is { } failed)
                return new CardListing(failed.Outcome, [], failed.Status, failed.RetryAfter, failed.Problem);
            if (response.StatusCode != HttpStatusCode.MultiStatus)
                return new CardListing(DavOutcome.Unexpected, [], Problem: $"REPORT answered {(int)response.StatusCode}");
            if (response.Content.Headers.ContentLength > MaxListingBytes)
                return new CardListing(DavOutcome.Unexpected, [], Problem: "the listing is too large");
            await using var stream = new LimitedStream(await response.Content.ReadAsStreamAsync(timeout.Token), MaxListingBytes,
                timeout.Token);
            var (hits, problem) = await ReadListingAsync(stream, book, names, whole, timeout.Token);
            return problem is null
                ? new CardListing(DavOutcome.Ok, hits)
                : new CardListing(DavOutcome.Unexpected, [], Problem: problem);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested &&
                                   ex is OperationCanceledException or ObjectDisposedException or IOException or HttpRequestException)
        {
            return new CardListing(DavOutcome.Unreachable, [], Problem: "no answer in time");
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is ObjectDisposedException or IOException or HttpRequestException)
        {
            // The answer was torn down because the caller gave up.
            throw new OperationCanceledException(ct);
        }
        catch (XmlException)
        {
            return new CardListing(DavOutcome.Unexpected, [], Problem: "the listing is not valid XML");
        }
        catch (InvalidDataException)
        {
            return new CardListing(DavOutcome.Unexpected, [], Problem: "the listing is too large");
        }
        catch (HttpRequestException)
        {
            return new CardListing(DavOutcome.Unreachable, [], Problem: "iCloud could not be reached");
        }
        catch (IOException)
        {
            return new CardListing(DavOutcome.Unreachable, [], Problem: "the connection to iCloud failed");
        }
    }

    /// The matching cards of a multistatus listing, or the problem with it: a card outside the
    /// book, a card without its data, a response whose own status is a failure, or a 507 anywhere,
    /// the book's own response included (iCloud cut the listing short).
    private static async Task<(List<CardHit> Hits, string? Problem)> ReadListingAsync(Stream stream, Uri book,
        IReadOnlyCollection<string> names, bool whole, CancellationToken ct)
    {
        var settings = XmlSettings.Clone();
        settings.Async = true;
        settings.MaxCharactersInDocument = MaxListingBytes;
        using var reader = XmlReader.Create(stream, settings);
        var hits = new List<CardHit>();
        var sawRoot = false;
        while (await reader.ReadAsync())
        {
            ct.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element || reader.NamespaceURI != Dav) continue;
            if (reader.LocalName == "multistatus")
            {
                sawRoot = true;
                continue;
            }
            if (reader.LocalName != "response" || reader.IsEmptyElement) continue;

            var entry = await ReadResponseAsync(reader);
            if ((entry.Status is not null && !IsSuccess(entry.Status)) || entry.CutShort) return ([], Incomplete);
            if (entry.Href is null) continue;
            if (!Uri.TryCreate(book, entry.Href, out var href)) return ([], OutsideBook);
            // The book's own response carries no card; properties it lacks (404) are no failure.
            if (Uri.Compare(href, book, UriComponents.HttpRequestUrl, UriFormat.UriEscaped, StringComparison.Ordinal) == 0)
                continue;
            if (!IsInBook(href, book)) return ([], OutsideBook);
            if (entry.Card is null) return ([], NoCardData);
            foreach (var name in names)
                if (VCard.IsNamed(entry.Card, name))
                {
                    hits.Add(new CardHit(href, name, entry.ETag, entry.LastModified, VCard.Rev(entry.Card), VCard.Uid(entry.Card),
                        whole ? VCard.IsOwnCard(entry.Card, name) : null));
                    break;
                }
        }
        if (!sawRoot) throw new XmlException("no multistatus");
        return (hits, null);
    }

    /// <param name="Status">The response's own status, when it has one in place of propstats.</param>
    /// <param name="CutShort">A propstat reports 507: iCloud left out part of the answer.</param>
    private readonly record struct ListingEntry(string? Href, string? Status, bool CutShort, string? ETag, DateTime? LastModified,
        string? Card);

    /// One DAV response: its href and the properties of its 2xx propstats. The reader ends on its end.
    private static async Task<ListingEntry> ReadResponseAsync(XmlReader reader)
    {
        string? href = null, responseStatus = null;
        string? etag = null, card = null;
        DateTime? modified = null;
        var cutShort = false;
        var depth = reader.Depth;
        await reader.ReadAsync();
        while (!(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) && !reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.NamespaceURI == Dav && reader.Depth == depth + 1 &&
                reader.LocalName == "href")
            {
                href = (await reader.ReadElementContentAsStringAsync()).Trim();
                continue;
            }
            if (reader.NodeType == XmlNodeType.Element && reader.NamespaceURI == Dav && reader.Depth == depth + 1 &&
                reader.LocalName == "status")
            {
                responseStatus = await reader.ReadElementContentAsStringAsync();
                continue;
            }
            if (reader.NodeType == XmlNodeType.Element && reader.NamespaceURI == Dav && reader.LocalName == "propstat" &&
                !reader.IsEmptyElement)
            {
                var (status, e, m, c) = await ReadPropstatAsync(reader);
                cutShort |= status?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, "507", ..];
                if (IsSuccess(status))
                {
                    etag ??= e;
                    modified ??= m;
                    card ??= c;
                }
                continue;
            }
            await reader.ReadAsync();
        }
        return new ListingEntry(href, responseStatus, cutShort, etag, modified, card);
    }

    private static async Task<(string? Status, string? ETag, DateTime? Modified, string? Card)> ReadPropstatAsync(XmlReader reader)
    {
        string? status = null, etag = null, card = null;
        DateTime? modified = null;
        var depth = reader.Depth;
        await reader.ReadAsync();
        while (!(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth) && !reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                switch (reader.NamespaceURI, reader.LocalName)
                {
                    case (Dav, "status"):
                        status = await reader.ReadElementContentAsStringAsync();
                        continue;
                    case (Dav, "getetag"):
                        etag = (await reader.ReadElementContentAsStringAsync()).Trim();
                        continue;
                    case (Dav, "getlastmodified"):
                        modified = DateTime.TryParse(await reader.ReadElementContentAsStringAsync(),
                            CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                            out var at) ? at : null;
                        continue;
                    case (CardDav, "address-data"):
                        card = await reader.ReadElementContentAsStringAsync();
                        continue;
                }
            }
            await reader.ReadAsync();
        }
        return (status, etag is { Length: > 0 } ? etag : null, modified, card);
    }

    /// <summary>The card at <paramref name="href"/> with its ETag.</summary>
    public Task<DavReply> GetCardAsync(Uri href, Uri book, ICloudCredentials credentials, CancellationToken ct) =>
        ResourceRequestAsync(HttpMethod.Get, href, book, credentials, null, VCardType, null, false, ct);

    /// <summary>
    /// Writes the card: over the version <paramref name="ifMatch"/> names, or, with
    /// <paramref name="create"/>, only where no card is.
    /// </summary>
    public Task<DavReply> PutCardAsync(Uri href, Uri book, string card, string? ifMatch, bool create,
        ICloudCredentials credentials, CancellationToken ct) =>
        ResourceRequestAsync(HttpMethod.Put, href, book, credentials, card, VCardType, ifMatch, create, ct);

    /// <summary>Removes the card if it is still the version <paramref name="ifMatch"/> names.</summary>
    public Task<DavReply> DeleteCardAsync(Uri href, Uri book, string ifMatch, ICloudCredentials credentials,
        CancellationToken ct) =>
        ResourceRequestAsync(HttpMethod.Delete, href, book, credentials, null, VCardType, ifMatch, false, ct);

    private const string VCardType = "text/vcard";

    /// <summary>
    /// One request to a resource in a collection: a card in the address book, an event in a
    /// calendar. Redirects are not followed: a resource's address is the one the listing gave or
    /// the hub made.
    /// </summary>
    private async Task<DavReply> ResourceRequestAsync(HttpMethod method, Uri href, Uri collection, ICloudCredentials credentials,
        string? body, string contentType, string? ifMatch, bool create, CancellationToken ct)
    {
        if (!IsInBook(href, collection))
            return new DavReply(DavOutcome.Unexpected, Problem: "a resource outside its collection was refused");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CardTimeLimit);
        using var request = Request(method, href, credentials);
        if (body is not null)
            request.Content = new StringContent(body, new UTF8Encoding(false), contentType);
        if (ifMatch is not null && EntityTagHeaderValue.TryParse(ifMatch, out var tag))
            request.Headers.IfMatch.Add(tag);
        else if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (create) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            await using var teardown = timeout.Token.Register(response.Dispose);
            if (Failure(response) is { } failed) return failed;
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400) return new DavReply(DavOutcome.Unexpected, status, Problem: $"iCloud answered {status}");
            var etag = response.Headers.ETag?.ToString();
            if (method != HttpMethod.Get || status != 200) return new DavReply(DavOutcome.Ok, status, etag);
            if (await ReadLimitedAsync(response.Content, MaxCardBytes, timeout.Token) is not { } bytes)
                return new DavReply(DavOutcome.Unexpected, status, Problem: "the card is too large");
            return new DavReply(DavOutcome.Ok, status, etag, Encoding.UTF8.GetString(bytes));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested &&
                                   ex is OperationCanceledException or ObjectDisposedException or IOException or HttpRequestException)
        {
            return new DavReply(DavOutcome.Unreachable, Problem: "no answer in time");
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is ObjectDisposedException or IOException or HttpRequestException)
        {
            // The answer was torn down because the caller gave up.
            throw new OperationCanceledException(ct);
        }
        catch (HttpRequestException)
        {
            return new DavReply(DavOutcome.Unreachable, Problem: "iCloud could not be reached");
        }
        catch (IOException)
        {
            return new DavReply(DavOutcome.Unreachable, Problem: "the connection to iCloud failed");
        }
    }

    private static HttpRequestMessage Request(HttpMethod method, Uri uri, ICloudCredentials credentials)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.AppleId}:{credentials.AppPassword}")));
        return request;
    }

    /// 401, 429 and 5xx as the failures they are; null for any other answer.
    private static DavReply? Failure(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (status == 401) return new DavReply(DavOutcome.Unauthorized, status, Problem: "iCloud answered 401");
        if (status != 429 && status < 500) return null;
        TimeSpan? retryAfter = null;
        if (response.Headers.RetryAfter is { } header)
        {
            var wait = header.Delta ?? (header.Date is { } date ? date - DateTimeOffset.UtcNow : null);
            if (wait is { } w) retryAfter = w < TimeSpan.Zero ? TimeSpan.Zero : w > MaxRetryAfter ? MaxRetryAfter : w;
        }
        return new DavReply(DavOutcome.Unreachable, status, RetryAfter: retryAfter, Problem: $"iCloud answered {status}");
    }

    /// A read-only stream that throws <see cref="InvalidDataException"/> past <c>limit</c> bytes and
    /// reads with <c>ct</c> whatever token its reader passes, since XmlReader passes none.
    private sealed class LimitedStream(Stream inner, long limit, CancellationToken ct) : Stream
    {
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
            return Count(await inner.ReadAsync(buffer, both.Token));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int Count(int read)
        {
            _read += read;
            if (_read > limit) throw new InvalidDataException("the answer is larger than allowed");
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
