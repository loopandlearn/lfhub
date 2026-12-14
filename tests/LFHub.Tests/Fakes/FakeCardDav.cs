using System.Net;
using System.Security;
using System.Text;

namespace LFHub.Tests.Fakes;

/// <summary>
/// An iCloud address book in memory, as the contact writer sees it: REPORT lists every card
/// (iCloud filters nothing), GET, PUT with If-Match and If-None-Match, and DELETE with If-Match.
/// Every card change gives a new ETag and last-modified time.
/// </summary>
internal sealed class FakeCardDav : HttpMessageHandler
{
    public static readonly Uri Book = new("https://p42-contacts.icloud.com/8172634509/carddavhome/card/");

    public sealed class Card
    {
        public required string Text { get; set; }
        public int Version { get; set; } = 1;
        public DateTime Modified { get; set; }
        public string ETag => $"\"v{Version}\"";
    }

    /// Cards by path below the book.
    public Dictionary<string, Card> Cards { get; } = [];

    public sealed record Seen(string Method, string Path, string? IfMatch, string? IfNoneMatch, string? Authorization, string? Body);

    public List<Seen> Requests { get; } = [];

    /// Answers a request in place of the book when it returns a status.
    public Func<HttpRequestMessage, HttpStatusCode?>? Fail { get; set; }

    /// Seconds to send as Retry-After with a failure.
    public int? RetryAfter { get; set; }

    /// Every request waits on this until it completes.
    public TaskCompletionSource? Hang { get; set; }

    /// Sends ETag with a PUT's answer.
    public bool PutReturnsETag { get; set; } = true;

    /// Requests this matches wait until cancelled.
    public Func<HttpRequestMessage, bool>? HangOn { get; set; }

    /// Leaves the cards out of a REPORT that asks for some of their fields; always, with <see cref="NeverCardData"/>.
    public bool CardDataOnlyWhole { get; set; }
    public bool NeverCardData { get; set; }

    /// Sends the REPORT answer cut off after this many bytes.
    public int? TruncateReportAt { get; set; }

    /// Sends this many bytes of a REPORT or GET answer's body and then nothing more, whatever
    /// token the reader passes, until the answer is disposed.
    public int? StallBodyAfter { get; set; }

    /// Adds a response with this status and no propstat for a card below the book, as iCloud does
    /// for a listing it cut short (507).
    public string? ExtraResponseStatus { get; set; }

    /// The status of the book's own response.
    public string BookStatus { get; set; } = "HTTP/1.1 200 OK";

    /// The bodies that stalled and were then torn down.
    public int StalledBodiesDisposed => _stalled.Count(s => s.Disposed);
    private readonly List<StallingStream> _stalled = [];

    private DateTime _clock = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    public void Add(string path, string text, DateTime? modified = null) =>
        Cards[path] = new Card { Text = text, Modified = modified ?? (_clock = _clock.AddMinutes(1)) };

    /// A card as LoopFollow makes it: a given name and a photo.
    public static string LoopFollowCard(string uid, string name) =>
        $"BEGIN:VCARD\r\nVERSION:3.0\r\nPRODID:-//Apple Inc.//iOS 18.0//EN\r\nN:;{name};;;\r\nFN:{name}\r\nUID:{uid}\r\n" +
        "PHOTO;TYPE=PNG;X-ABCROP-RECTANGLE=ABClipRect_1&0&0&300&300&abc:iVBORw0KGgo=\r\nX-IMAGETYPE:PHOTO\r\n" +
        "X-IMAGEHASH:abc==\r\nREV:2026-11-30T10:00:00Z\r\nEND:VCARD\r\n";

    public int Count(string method) => Requests.Count(r => r.Method == method);

    /// Each request takes this long before it is answered.
    public TimeSpan Delay { get; set; }

    /// The most requests that were in flight at once.
    public int MostAtOnce { get; private set; }
    private int _inFlight;
    private readonly Lock _sync = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.AbsolutePath;
        lock (_sync)
        {
            Requests.Add(new Seen(request.Method.Method, path, request.Headers.IfMatch.FirstOrDefault()?.ToString(),
                request.Headers.IfNoneMatch.FirstOrDefault()?.ToString(), request.Headers.Authorization?.ToString(), body));
            MostAtOnce = Math.Max(MostAtOnce, ++_inFlight);
        }
        try
        {
            if (HangOn?.Invoke(request) == true) await Task.Delay(Timeout.Infinite, ct);
            if (Hang is { } hang) await hang.Task.WaitAsync(ct);
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            lock (_sync) return Answer(request, path, body);
        }
        finally
        {
            lock (_sync) _inFlight--;
        }
    }

    private HttpResponseMessage Answer(HttpRequestMessage request, string path, string? body)
    {
        if (Fail?.Invoke(request) is { } failed)
        {
            var failure = new HttpResponseMessage(failed);
            if (RetryAfter is { } seconds) failure.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
            return failure;
        }

        if (!path.StartsWith(Book.AbsolutePath, StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
        var name = path[Book.AbsolutePath.Length..];
        switch (request.Method.Method)
        {
            case "REPORT":
                return Report(!NeverCardData && !(CardDataOnlyWhole && body!.Contains("<c:prop", StringComparison.Ordinal)));
            case "GET":
                if (!Cards.TryGetValue(name, out var found)) return new HttpResponseMessage(HttpStatusCode.NotFound);
                var get = new HttpResponseMessage(HttpStatusCode.OK) { Content = Body(Encoding.UTF8.GetBytes(found.Text)) };
                get.Headers.ETag = System.Net.Http.Headers.EntityTagHeaderValue.Parse(found.ETag);
                return get;
            case "PUT":
                {
                    var exists = Cards.TryGetValue(name, out var card);
                    if (request.Headers.IfNoneMatch.Count > 0 && exists) return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
                    if (request.Headers.IfMatch.FirstOrDefault() is { } match && (!exists || match.ToString() != card!.ETag))
                        return new HttpResponseMessage(exists ? HttpStatusCode.PreconditionFailed : HttpStatusCode.NotFound);
                    if (exists)
                    {
                        card!.Text = body!;
                        card.Version++;
                        card.Modified = _clock = _clock.AddMinutes(1);
                    }
                    else Add(name, body!);
                    var put = new HttpResponseMessage(exists ? HttpStatusCode.NoContent : HttpStatusCode.Created);
                    if (PutReturnsETag) put.Headers.ETag = System.Net.Http.Headers.EntityTagHeaderValue.Parse(Cards[name].ETag);
                    return put;
                }
            case "DELETE":
                {
                    if (!Cards.TryGetValue(name, out var card)) return new HttpResponseMessage(HttpStatusCode.NotFound);
                    if (request.Headers.IfMatch.FirstOrDefault()?.ToString() != card.ETag)
                        return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
                    Cards.Remove(name);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
        }
        return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
    }

    private HttpResponseMessage Report(bool cardData)
    {
        var xml = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?><multistatus xmlns="DAV:" xmlns:C="urn:ietf:params:xml:ns:carddav">""");
        xml.Append($"<response><href>{Book.AbsolutePath}</href><propstat><prop><getetag>\"book\"</getetag></prop><status>{BookStatus}</status></propstat></response>");
        if (ExtraResponseStatus is { } extra)
            xml.Append($"<response><href>{Book.AbsolutePath}more.vcf</href><status>{extra}</status></response>");
        foreach (var (name, card) in Cards)
            xml.Append($"<response><href>{Book.AbsolutePath}{name}</href><propstat><prop><getetag>{SecurityElement.Escape(card.ETag)}</getetag>" +
                       $"<getlastmodified>{card.Modified:R}</getlastmodified>{(cardData ? $"<C:address-data>{SecurityElement.Escape(card.Text)}</C:address-data>" : "")}</prop>" +
                       "<status>HTTP/1.1 200 OK</status></propstat></response>");
        xml.Append("</multistatus>");
        var bytes = Encoding.UTF8.GetBytes(xml.ToString());
        if (TruncateReportAt is { } cut && cut < bytes.Length) bytes = bytes[..cut];
        return new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = Body(bytes) };
    }

    private HttpContent Body(byte[] bytes)
    {
        if (StallBodyAfter is not { } after) return new ByteArrayContent(bytes);
        var stream = new StallingStream(bytes[..Math.Min(after, bytes.Length)]);
        _stalled.Add(stream);
        return new StreamContent(stream);
    }

    /// Gives its bytes, then blocks every read, sync or async and deaf to tokens, until disposed.
    private sealed class StallingStream(byte[] head) : Stream
    {
        private int _position;
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed => _disposed.Task.IsCompleted;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < head.Length)
            {
                var n = Math.Min(buffer.Length, head.Length - _position);
                head.AsMemory(_position, n).CopyTo(buffer);
                _position += n;
                return n;
            }
            await _disposed.Task;
            throw new ObjectDisposedException(nameof(StallingStream));
        }

        protected override void Dispose(bool disposing)
        {
            _disposed.TrySetResult();
            base.Dispose(disposing);
        }
    }
}
