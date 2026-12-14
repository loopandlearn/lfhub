using System.Collections.Concurrent;
using System.Threading.Channels;
using LFHub.Apns;
using LFHub.Db;

namespace LFHub.ICloud;

/// <summary>What one device's contact cards should show now.</summary>
/// <param name="Apns">Where a notice about the device's iCloud goes; null when the device cannot be pushed to.</param>
/// <param name="ReadingAt">When the reading the cards show was taken.</param>
/// <param name="Unnamed">Card types the settings ask for that have no usable name.</param>
/// <param name="NoTimeZone">The app uploaded no time zone the hub knows: nothing is written.</param>
public sealed record ContactJob(Guid DeviceId, ApnsConfig? Apns, IReadOnlyList<ContactCard> Cards, DateTime ReadingAt,
    IReadOnlyList<string>? Unnamed = null, bool NoTimeZone = false)
{
    /// <summary>What the device's calendar event should be; null when the device's calendar is off.</summary>
    public CalendarEntry? Calendar { get; init; }

    /// <summary>
    /// The device's calendar is off, or its app does not report the calendar feature: the hub's
    /// event, if there is one, is removed.
    /// </summary>
    public bool CalendarGone { get; init; }
}

/// <summary>
/// Writes the contact cards in iCloud on its own worker, so the engine hands over what the
/// cards should show and goes on at once: a slow or hanging iCloud never delays an alarm.
/// One job waits per device and a newer one replaces it. A card is written when its image
/// changed, at most once per <see cref="CardSpacing"/> of readings, except when the reading
/// turns stale. iCloud's 429 and 5xx back the device off (<see cref="Backoff"/>, or Retry-After
/// when longer); a timeout or a failed connection is tried once more after
/// <see cref="TransportRetry"/>. A card iCloud refuses on its own (a 403, a card that is not a
/// vCard, one that keeps changing) backs off that card alone, and its stale image still goes out.
/// A 401 that is still there after <see cref="UnauthorizedConfirm"/> stops all writing for the
/// device until its credentials are set again and sends it a notice, until one is delivered.
/// A card no job has asked for in <see cref="IdleStale"/> gets the stale image, over the version
/// the hub wrote only. Every result is recorded under the credentials' generation, so a write
/// that ends after the credentials were changed or removed records nothing.
/// <para>
/// The calendar event is written after the cards, under the same gate and on the same terms: once
/// per reading, at most once per <see cref="CardSpacing"/>, and a 401 counts for the whole device.
/// Any other failure of the calendar backs off the calendar alone, and the cards' failures do not
/// hold it back. The event is one resource of the hub's own in the chosen calendar
/// (<see cref="ICalendar.ResourceName"/>), written over in place; no other event is touched. It
/// is removed, in one attempt, when the reading turns stale, when the calendar is turned off or
/// the app does not report the calendar feature, when the calendar chosen changes and when the
/// credentials or the device are removed.
/// </para>
/// </summary>
public sealed class ICloudWriter
{
    /// The least time between the readings of two writes of a card.
    public static readonly TimeSpan CardSpacing = TimeSpan.FromSeconds(270);
    public static readonly TimeSpan TransportRetry = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan[] Backoff =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30)];

    /// How long one device's write may take, every request included.
    public static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(45);

    /// How long the stale images may take when credentials or a device are removed.
    public static readonly TimeSpan StaleWriteLimit = TimeSpan.FromSeconds(20);

    /// How often a device without credentials, or whose credentials Apple refused, is looked up again.
    public static readonly TimeSpan AccountRecheck = TimeSpan.FromMinutes(5);

    /// How long after a first 401 the second attempt runs that confirms it.
    public static readonly TimeSpan UnauthorizedConfirm = TimeSpan.FromMinutes(2);

    /// How long a calendar not found, or found more than once, waits before the next search.
    public static readonly TimeSpan CalendarRecheck = TimeSpan.FromMinutes(5);

    /// How long a card type found ambiguous or missing, or duplicates that cannot be removed, wait before the next search.
    public static readonly TimeSpan HoldRecheck = TimeSpan.FromHours(1);

    /// A card the hub made that is gone again within this time is not made again.
    public static readonly TimeSpan CreateFuse = TimeSpan.FromDays(1);

    /// A card no job asked for in this time gets the stale image: the engine's StaleAfter.
    public static readonly TimeSpan IdleStale = TimeSpan.FromMinutes(12);

    /// How often the cards no job asks for are looked at.
    public static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(30);

    /// What is known of a device with no job for this long is dropped.
    public static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(1);

    /// More cards than this with one name: none is removed and the type is ambiguous.
    public const int MaxMatches = 2000;

    /// The most duplicates removed in one write; the rest wait for the next.
    public const int RemovalsPerWrite = 25;

    public const string UnauthorizedTitle = "Watch BG is not updating";

    public const string UnauthorizedBody =
        "Apple rejected the app-specific password LoopFollow Hub uses for your iCloud contacts and calendar. " +
        "The BG on your watch may be old or missing. Open LoopFollow to enter a new one.";

    /// How long one device's write may take; tests set it shorter than <see cref="WriteBudget"/>.
    internal TimeSpan WriteBudgetLimit { get; init; } = WriteBudget;

    /// The pause between two removals: five a second at most. Tests set it to zero.
    internal TimeSpan RemovalSpacing { get; init; } = TimeSpan.FromMilliseconds(200);

    private readonly IHubStore _store;
    private readonly ICloudDavClient _dav;
    private readonly IApnsClient _apns;
    private readonly ILogger _log;
    private readonly TimeProvider _time;
    private readonly ContactImageRenderer _renderer;

    private readonly ConcurrentDictionary<Guid, ContactJob> _pending = new();
    private readonly Channel<Guid> _signal = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<Guid, DeviceMemory> _memory = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    public ICloudWriter(IHubStore store, ICloudDavClient dav, IApnsClient apns, ILoggerFactory logs, TimeProvider time,
        ContactImageRenderer? renderer = null)
    {
        _store = store;
        _dav = dav;
        _apns = apns;
        _log = logs.CreateLogger<ICloudWriter>();
        _time = time;
        _renderer = renderer ?? ContactImageRenderer.Shared;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>What the device's cards should show; replaces the job still waiting for it. Never blocks.</summary>
    public void Submit(ContactJob job)
    {
        _pending[job.DeviceId] = job;
        _signal.Writer.TryWrite(job.DeviceId);
    }

    /// <summary>Drops what is known of the device's iCloud, so the next job reads its credentials again.</summary>
    public void Forget(Guid deviceId) => _memory.TryRemove(deviceId, out _);

    /// <summary>Writes the jobs as they come, and every <see cref="SweepEvery"/> the idle cards, until <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            var nextSweep = UtcNow + SweepEvery;
            Task<bool>? signal = null;
            while (!ct.IsCancellationRequested)
            {
                signal ??= _signal.Reader.WaitToReadAsync(ct).AsTask();
                var wait = nextSweep - UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    using var nap = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    await Task.WhenAny(signal, Task.Delay(wait, _time, nap.Token));
                    await nap.CancelAsync();
                }
                ct.ThrowIfCancellationRequested();
                if (signal.IsCompleted)
                {
                    if (!await signal) return;
                    signal = null;
                    await ProcessPendingAsync(ct);
                }
                if (UtcNow >= nextSweep)
                {
                    await SweepAsync(ct);
                    nextSweep = UtcNow + SweepEvery;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>Writes every job that waits now, one device after another.</summary>
    internal async Task ProcessPendingAsync(CancellationToken ct)
    {
        while (_signal.Reader.TryRead(out var deviceId))
        {
            if (!_pending.TryRemove(deviceId, out var job)) continue;
            try
            {
                await ProcessAsync(job, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The message can carry an address; the type is enough to follow it up.
                _log.LogWarning("iCloud write for {Device} failed: {Error}", deviceId, ex.GetType().Name);
            }
        }
    }

    private sealed class DeviceMemory
    {
        public long? Generation;
        public readonly Dictionary<string, CardMemory> Cards = [];
        public DateTime? WaitUntil;
        public int BackoffStep;
        public bool TransportRetried;
        public DateTime? AccountCheckedAt;
        /// No credentials, or Apple refused them: looked up again after <see cref="AccountRecheck"/>.
        public bool Idle;
        public ContactJob? LastJob;
        public DateTime LastJobAt;
        /// The first of the 401s not yet confirmed.
        public DateTime? UnauthorizedAt;
        public bool NoticeFailureLogged;
        public bool NoTimeZoneRecorded;
        /// Cancels the write that runs for the device, so removing its credentials need not wait for it.
        public CancellationTokenSource? Running;
        public CalendarMemory Calendar = new();

        public CardMemory Card(string type)
        {
            if (!Cards.TryGetValue(type, out var card)) Cards[type] = card = new CardMemory();
            return card;
        }
    }

    private sealed class CardMemory
    {
        public string? Fingerprint;
        /// When the last image with a value was written, and the time of its reading.
        public DateTime? WrittenAt;
        public DateTime? WrittenReadingAt;
        public bool WrittenStale;
        /// The card as last read or written, and its ETag; null until read.
        public string? Body;
        /// The base64 of the image the hub last wrote to the card.
        public string? Photo;
        public string? ETag;
        /// The type is ambiguous or missing under this name until then.
        public DateTime? HoldUntil;
        public string? HeldName;
        /// A refused write backs this card off until then.
        public DateTime? ErrorUntil;
        public int ErrorStep;
        /// Duplicates that could not be removed are searched for again from then.
        public DateTime? CleanupRecheckAt;
        /// When a job last asked for the card.
        public DateTime? AskedAt;
        public bool NoNameRecorded;
    }

    private sealed class CalendarMemory
    {
        public string? Fingerprint;
        /// When the event was last written, and the time of its reading.
        public DateTime? WrittenAt;
        public DateTime? WrittenReadingAt;
        /// The hub's event is in iCloud, as last read from the store or written.
        public bool HasEvent;
        /// The calendar chosen was not found, or is not in iCloud, until then.
        public DateTime? HoldUntil;
        public string? HeldKey;
        /// A failed write backs the calendar off until then.
        public DateTime? WaitUntil;
        public int BackoffStep;
        public bool TransportRetried;
    }

    /// <summary>
    /// Whether the job asks for something of the calendar: the event's removal while there is
    /// one, or a new reading's event as the spacing allows.
    /// </summary>
    private static bool CalendarDue(ContactJob job, DeviceMemory memory, DateTime now)
    {
        var cal = memory.Calendar;
        if (job.CalendarGone || job.Calendar is { Stale: true }) return cal.HasEvent;
        if (job.Calendar is not { } entry) return false;
        if (cal.WaitUntil > now) return false;
        if (cal.HoldUntil > now && cal.HeldKey == entry.CalendarKey) return false;
        if (cal.Fingerprint == entry.Fingerprint) return false;
        if (cal.WrittenReadingAt is not { } writtenReading || cal.WrittenAt is not { } writtenAt) return true;
        return job.ReadingAt - writtenReading >= CardSpacing || now - writtenAt >= CardSpacing;
    }

    private static bool IsDue(ContactCard card, DeviceMemory memory, DateTime readingAt, DateTime now)
    {
        var mem = memory.Card(card.Type);
        if (mem.HoldUntil > now && mem.HeldName == card.Name) return false;
        if (mem.Fingerprint == card.Fingerprint) return false;
        if (card.Frame.Stale) return true;
        if (mem.ErrorUntil > now) return false;
        if (mem.WrittenReadingAt is not { } writtenReading || mem.WrittenAt is not { } writtenAt) return true;
        // A new reading as often as the spacing allows; the same reading again (new settings) once the spacing has passed.
        return readingAt - writtenReading >= CardSpacing || now - writtenAt >= CardSpacing;
    }

    private static bool NeedsRecording(ContactJob job, DeviceMemory memory) =>
        (job.NoTimeZone && !memory.NoTimeZoneRecorded) ||
        (job.Unnamed ?? []).Any(type => !memory.Card(type).NoNameRecorded);

    private async Task ProcessAsync(ContactJob job, CancellationToken ct)
    {
        var now = UtcNow;
        var memory = _memory.GetOrAdd(job.DeviceId, _ => new DeviceMemory());
        memory.LastJobAt = now;
        if (job.Cards.Count > 0) memory.LastJob = job;
        foreach (var card in job.Cards) memory.Card(card.Type).AskedAt = now;
        // The cards' backoff leaves the calendar free, unless it waits to confirm a 401.
        var cardsWait = memory.WaitUntil > now;
        if (cardsWait && (memory.UnauthorizedAt is not null || !CalendarDue(job, memory, now))) return;
        if (memory.Idle && memory.AccountCheckedAt is { } checkedAt && now - checkedAt < AccountRecheck) return;
        if (memory.Generation is not null && !NeedsRecording(job, memory) &&
            !job.Cards.Any(c => IsDue(c, memory, job.ReadingAt, now)) && !CalendarDue(job, memory, now))
            return;

        var gate = _gates.GetOrAdd(job.DeviceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        using var running = CancellationTokenSource.CreateLinkedTokenSource(ct);
        memory.Running = running;
        try
        {
            var account = await _store.ICloudAccountAsync(job.DeviceId);
            memory.AccountCheckedAt = now;
            if (account is null)
            {
                memory.Idle = true;
                return;
            }
            if (account.Generation != memory.Generation)
            {
                memory.Cards.Clear();
                memory.Generation = account.Generation;
                memory.BackoffStep = 0;
                memory.TransportRetried = false;
                memory.UnauthorizedAt = null;
                memory.NoTimeZoneRecorded = false;
                memory.Calendar = new CalendarMemory();
                foreach (var card in job.Cards) memory.Card(card.Type).AskedAt = now;
            }
            memory.Idle = account.Status == ICloudStatus.Unauthorized;
            if (memory.Idle)
            {
                if (account.NoticeSentAt is null) await NoticeAsync(job, account, ct);
                return;
            }
            if (account.Endpoints is not { AddressBook: var book }) return;
            memory.Calendar.HasEvent = account.CalendarRef?.Event is not null;

            var write = new Write(job.DeviceId, account, book, memory,
                new Dictionary<string, ICloudCardState>(account.Cards ?? new Dictionary<string, ICloudCardState>()),
                new Dictionary<string, ICloudCardRef>(account.Refs ?? new Dictionary<string, ICloudCardRef>()), now, job.ReadingAt);

            if (job.NoTimeZone)
            {
                // Removing the event needs no time zone.
                if (job.CalendarGone && memory.Calendar.HasEvent) await CalendarStepAsync(write, job, running);
                if (!cardsWait && !memory.NoTimeZoneRecorded &&
                    await _store.SaveICloudContactAsync(job.DeviceId, account.Generation, ICloudStatus.NoTimeZone, false, write.Cards, write.Refs))
                    memory.NoTimeZoneRecorded = true;
                return;
            }
            memory.NoTimeZoneRecorded = false;
            if (cardsWait)
            {
                var refused = await CalendarStepAsync(write, job, running);
                if (refused is { Outcome: DavOutcome.Unauthorized }) await FinishAsync(job, write, refused, null, ct);
                return;
            }
            foreach (var type in job.Unnamed ?? [])
            {
                write.Cards[type] = (write.Cards.GetValueOrDefault(type) ?? new ICloudCardState(ICloudCardStates.NoName, 0, 0)) with
                {
                    State = ICloudCardStates.NoName,
                };
                memory.Card(type).NoNameRecorded = true;
            }
            foreach (var card in job.Cards) memory.Card(card.Type).NoNameRecorded = false;

            var due = job.Cards.Where(c => IsDue(c, memory, job.ReadingAt, now)).ToList();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(running.Token);
            budget.CancelAfter(WriteBudgetLimit);
            DavReply? failure = null;
            foreach (var card in due)
            {
                DavReply? result;
                try
                {
                    result = await WriteCardAsync(write, card, due, budget.Token);
                }
                catch (OperationCanceledException) when (!running.IsCancellationRequested)
                {
                    result = new DavReply(DavOutcome.Unreachable, Problem: "the write took too long");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The message can carry an address; the type is enough to follow it up. The calendar still runs.
                    result = new DavReply(DavOutcome.Unreachable, Problem: ex.GetType().Name);
                }
                if (result is null) continue;
                if (result.Outcome != DavOutcome.Unexpected)
                {
                    failure = result;
                    break;
                }
                CardFailed(write, card, result);
            }
            var calendar = failure is { Outcome: DavOutcome.Unauthorized }
                ? null
                : await CalendarRefusedAsync(write, job, await CalendarStepAsync(write, job, running));
            await FinishAsync(job, write, calendar is { Outcome: DavOutcome.Unauthorized } ? calendar : failure,
                calendar is { Outcome: DavOutcome.Unauthorized } ? null : calendar, ct);
        }
        catch (OperationCanceledException) when (running.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // The credentials or the device are being removed; that path writes the stale images.
        }
        finally
        {
            memory.Running = null;
            gate.Release();
        }
    }

    /// One device's write: the account, what is stored for its cards, and what changed.
    private sealed record Write(Guid DeviceId, ICloudAccount Account, Uri Book, DeviceMemory Memory,
        Dictionary<string, ICloudCardState> Cards, Dictionary<string, ICloudCardRef> Refs, DateTime Now, DateTime ReadingAt)
    {
        public bool Wrote { get; set; }

        /// The cards of the names in <see cref="Listed"/>, from this write's search; null before it.
        public IReadOnlyList<CardHit>? Listing { get; set; }
        public HashSet<string> Listed { get; set; } = [];
    }

    /// A refusal of one card: that card backs off; the others and the device go on.
    private void CardFailed(Write write, ContactCard card, DavReply failure)
    {
        var mem = write.Memory.Card(card.Type);
        var wait = Backoff[Math.Min(mem.ErrorStep, Backoff.Length - 1)];
        mem.ErrorStep++;
        mem.ErrorUntil = write.Now + wait;
        mem.Body = null;
        mem.ETag = null;
        write.Cards[card.Type] = (write.Cards.GetValueOrDefault(card.Type) ?? new ICloudCardState(ICloudCardStates.Error, 0, 0)) with
        {
            State = ICloudCardStates.Error,
        };
        _log.LogWarning("Contact card {Type} for {Device} not written ({Problem}); next try in {Wait} s",
            card.Type, write.DeviceId, failure.Problem ?? $"status {failure.Status}", (int)wait.TotalSeconds);
    }

    /// <param name="failure">The cards' failure, or a 401 from either part.</param>
    /// <param name="calendarFailure">The calendar's failure other than a 401; it sets the status when the cards had none.</param>
    private async Task FinishAsync(ContactJob job, Write write, DavReply? failure, DavReply? calendarFailure, CancellationToken ct)
    {
        var memory = write.Memory;
        string status;
        if (failure is null)
        {
            status = calendarFailure is { Outcome: DavOutcome.Unreachable } calendar
                ? calendar.Status == 429 ? ICloudStatus.Throttled : ICloudStatus.Unreachable
                : ICloudStatus.Ok;
            memory.BackoffStep = 0;
            memory.TransportRetried = false;
            memory.UnauthorizedAt = null;
        }
        else if (failure.Outcome == DavOutcome.Unauthorized && memory.UnauthorizedAt is null)
        {
            // One 401 can be iCloud's own hiccup: it counts once a second attempt gets one too.
            memory.UnauthorizedAt = write.Now;
            memory.WaitUntil = write.Now + UnauthorizedConfirm;
            status = write.Account.Status;
            _log.LogWarning("iCloud answered 401 for {Device}; trying again in {Wait} s", job.DeviceId,
                (int)UnauthorizedConfirm.TotalSeconds);
        }
        else if (failure.Outcome == DavOutcome.Unauthorized)
        {
            status = ICloudStatus.Unauthorized;
            memory.Idle = true;
            if (await _store.MarkICloudUnauthorizedAsync(job.DeviceId, write.Account.Generation))
            {
                _log.LogWarning("iCloud refused the credentials of {Device}; its contact cards and calendar are not written until they are set again",
                    job.DeviceId);
                await _store.SaveICloudContactAsync(job.DeviceId, write.Account.Generation, status, write.Wrote, write.Cards, write.Refs);
                await NoticeAsync(job, write.Account, ct);
            }
            return;
        }
        else
        {
            status = failure.Status == 429 ? ICloudStatus.Throttled : ICloudStatus.Unreachable;
            TimeSpan wait;
            if (failure.Outcome == DavOutcome.Unreachable && failure.Status == 0 && !memory.TransportRetried)
            {
                memory.TransportRetried = true;
                wait = TransportRetry;
            }
            else
            {
                wait = Backoff[Math.Min(memory.BackoffStep, Backoff.Length - 1)];
                if (failure.RetryAfter > wait) wait = failure.RetryAfter.Value;
                memory.BackoffStep++;
            }
            memory.WaitUntil = write.Now + wait;
            _log.LogWarning("iCloud write for {Device} failed ({Problem}); next try in {Wait} s",
                job.DeviceId, failure.Problem ?? $"status {failure.Status}", (int)wait.TotalSeconds);
        }

        if (!await _store.SaveICloudContactAsync(job.DeviceId, write.Account.Generation, status, write.Wrote, write.Cards, write.Refs))
        {
            // The credentials changed or were removed during the write.
            memory.Cards.Clear();
            memory.Generation = null;
        }
    }

    /// <summary>Tells the device that Apple refused its password, and records it once the push is accepted.</summary>
    private async Task NoticeAsync(ContactJob job, ICloudAccount account, CancellationToken ct)
    {
        var memory = _memory.GetOrAdd(job.DeviceId, _ => new DeviceMemory());
        PushResult? sent = null;
        if (job.Apns is { } apns) sent = await _apns.SendNoticeAsync(apns, UnauthorizedTitle, UnauthorizedBody, ct);
        if (sent is { Delivered: true })
        {
            await _store.MarkICloudNoticeSentAsync(job.DeviceId, account.Generation);
            memory.NoticeFailureLogged = false;
        }
        else if (!memory.NoticeFailureLogged)
        {
            memory.NoticeFailureLogged = true;
            _log.LogWarning("The iCloud notice to {Device} did not go out ({Status}); it is sent again later",
                job.DeviceId, sent?.Status ?? "no push token");
        }
    }

    /// <summary>Writes one card; null when done, else the failure.</summary>
    private async Task<DavReply?> WriteCardAsync(Write write, ContactCard card, IReadOnlyList<ContactCard> due,
        CancellationToken ct)
    {
        var mem = write.Memory.Card(card.Type);
        var state = write.Cards.GetValueOrDefault(card.Type);
        var png = _renderer.Png(card.Frame);
        var searchAgain = state is { CleanupPending: true } && !(mem.CleanupRecheckAt > write.Now);

        if (write.Refs.TryGetValue(card.Type, out var known) && !searchAgain &&
            Uri.TryCreate(known.Href, UriKind.Absolute, out var knownHref))
        {
            if (known.Name is { } oldName && !string.Equals(oldName, card.Name, StringComparison.Ordinal))
            {
                // The app's name changed: the card found under the old one is left stale and the new name is looked for.
                var stale = _renderer.Png(card.Frame with { Primary = "", Extras = [], Stale = true });
                var left = await UpdateAsync(write, knownHref, known.Uid, oldName, stale, new CardMemory(), ct);
                if (left is { Outcome: DavOutcome.Unauthorized or DavOutcome.Unreachable }) return left;
                write.Refs.Remove(card.Type);
                mem.Body = null;
                mem.ETag = null;
            }
            else
            {
                var updated = await UpdateAsync(write, knownHref, known.Uid, card.Name, png, mem, ct);
                if (updated is null)
                {
                    Written(write, card, mem);
                    write.Refs[card.Type] = known with { Name = card.Name };
                    write.Cards[card.Type] = state is null or { State: ICloudCardStates.Error or ICloudCardStates.NoName }
                        ? (state ?? new ICloudCardState(ICloudCardStates.Ok, 1, 0)) with { State = ICloudCardStates.Ok }
                        : state;
                    return null;
                }
                if (updated is not { Outcome: DavOutcome.Ok, Status: 404 }) return updated;
                write.Refs.Remove(card.Type);
            }
        }
        return await AdoptAsync(write, card, due, state, png, mem, ct);
    }

    private static void Written(Write write, ContactCard card, CardMemory mem)
    {
        mem.Fingerprint = card.Fingerprint;
        mem.WrittenStale = card.Frame.Stale;
        // A stale image does not hold back the next value.
        if (!card.Frame.Stale)
        {
            mem.WrittenAt = write.Now;
            mem.WrittenReadingAt = write.ReadingAt;
        }
        mem.HoldUntil = null;
        mem.ErrorUntil = null;
        mem.ErrorStep = 0;
        write.Wrote = true;
    }

    /// <summary>
    /// Leaves the type unwritten under this name for <see cref="HoldRecheck"/>. The card written
    /// so far, if any, gets a stale image, so it shows no value no one updates, and is forgotten.
    /// </summary>
    private async Task HoldAsync(Write write, ContactCard card, CardMemory mem, ICloudCardState state, CancellationToken ct)
    {
        write.Cards[card.Type] = state;
        mem.HoldUntil = write.Now + HoldRecheck;
        mem.HeldName = card.Name;
        mem.Fingerprint = null;
        if (write.Refs.Remove(card.Type, out var known) && Uri.TryCreate(known.Href, UriKind.Absolute, out var href))
        {
            var stale = _renderer.Png(card.Frame with { Primary = "", Extras = [], Stale = true });
            await UpdateAsync(write, href, known.Uid, known.Name ?? card.Name, stale, new CardMemory(), ct);
        }
        mem.Body = null;
        mem.ETag = null;
    }

    /// <summary>
    /// The cards named <paramref name="name"/>, from one search of the address book per write for
    /// every due type that has to be found; null with the failure when the search failed.
    /// </summary>
    private async Task<(IReadOnlyList<CardHit>? Hits, DavReply? Failure)> FindAsync(Write write, string name,
        IReadOnlyList<ContactCard> due, CancellationToken ct)
    {
        if (write.Listing is not { } listing || !write.Listed.Contains(name))
        {
            var names = due
                .Where(c => !write.Refs.ContainsKey(c.Type) || write.Cards.GetValueOrDefault(c.Type) is { CleanupPending: true })
                .Select(c => c.Name)
                .Append(name)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var found = await _dav.ListCardsAsync(write.Book, names, write.Account.Credentials, ct);
            if (found.Outcome != DavOutcome.Ok) return (null, ListingFailed(found));
            write.Listing = listing = found.Hits;
            write.Listed = [.. names];
        }
        return (listing.Where(h => h.Name == name).ToList(), null);
    }

    /// <summary>
    /// Finds the card by its name: adopts the one there is, makes one when there is none, or,
    /// of several, keeps the newest and removes the others once every one of them is known to
    /// hold nothing but the name and a photo, after the kept one is written.
    /// </summary>
    private async Task<DavReply?> AdoptAsync(Write write, ContactCard card, IReadOnlyList<ContactCard> due,
        ICloudCardState? state, byte[] png, CardMemory mem, CancellationToken ct)
    {
        var credentials = write.Account.Credentials;
        var removed = state?.RemovedDuplicates ?? 0;
        var createdAt = state?.CreatedAt;
        var (hits, failure) = await FindAsync(write, card.Name, due, ct);
        if (hits is null) return failure;

        if (hits.Count > MaxMatches)
        {
            await HoldAsync(write, card, mem, new ICloudCardState(ICloudCardStates.Ambiguous, hits.Count, removed, createdAt), ct);
            return null;
        }

        if (hits.Count == 0)
        {
            if (createdAt is { } made && write.Now - made < CreateFuse)
            {
                await HoldAsync(write, card, mem, new ICloudCardState(ICloudCardStates.Missing, 0, removed, createdAt), ct);
                return null;
            }
            var uid = "lfhub-" + Guid.NewGuid().ToString("D");
            var href = new Uri(write.Book, uid + ".vcf");
            var put = await _dav.PutCardAsync(href, write.Book, VCard.New(uid, card.Name, png), null, true, credentials, ct);
            if (!put.Success) return Failed(put, "creating the card");
            // Recorded before the read-back, so a card made is counted against the fuse whatever follows.
            write.Cards[card.Type] = new ICloudCardState(ICloudCardStates.Created, 0, removed, write.Now);
            var back = await _dav.GetCardAsync(href, write.Book, credentials, ct);
            if (!back.Success || back.Body is null || VCard.Uid(back.Body) != uid)
                return back.Outcome == DavOutcome.Ok ? new DavReply(DavOutcome.Unexpected, back.Status, Problem: "the new card did not read back") : back;
            mem.Body = back.Body;
            mem.ETag = back.ETag;
            mem.Photo = Convert.ToBase64String(png);
            write.Refs[card.Type] = new ICloudCardRef(href.AbsoluteUri, uid, card.Name);
            Written(write, card, mem);
            _log.LogInformation("Contact card {Type} made for {Device}", card.Type, write.DeviceId);
            return null;
        }

        if (hits.Count > 1)
        {
            // Every card with the name is read whole before anything is written or removed: one that
            // holds more than the name and a photo is someone's contact, and then nothing is done for the type.
            var whole = await _dav.ListCardsAsync(write.Book, [card.Name], credentials, ct, whole: true);
            if (whole.Outcome != DavOutcome.Ok) return ListingFailed(whole);
            hits = whole.Hits;
            if (hits.Count == 0) return new DavReply(DavOutcome.Unexpected, Problem: "the cards went away while they were read");
            if (hits.Any(h => h.OwnCard != true))
            {
                await HoldAsync(write, card, mem, new ICloudCardState(ICloudCardStates.Ambiguous, hits.Count, removed, createdAt), ct);
                return null;
            }
        }

        var keeper = hits
            .OrderByDescending(h => h.LastModified ?? DateTime.MinValue)
            .ThenByDescending(h => h.Rev, StringComparer.Ordinal)
            .ThenBy(h => h.Href.AbsoluteUri, StringComparer.Ordinal)
            .First();
        var others = hits.Where(h => !ReferenceEquals(h, keeper)).OrderBy(h => h.Href.AbsoluteUri, StringComparer.Ordinal).ToList();

        mem.Body = null;
        mem.ETag = null;
        var keeperUid = keeper.Uid ?? "";
        var written = await UpdateAsync(write, keeper.Href, keeperUid, card.Name, png, mem, ct);
        if (written is not null)
            return written is { Outcome: DavOutcome.Ok, Status: 404 }
                ? new DavReply(DavOutcome.Unexpected, 404, Problem: "the card went away while it was written")
                : written;
        Written(write, card, mem);
        write.Refs[card.Type] = new ICloudCardRef(keeper.Href.AbsoluteUri, keeperUid, card.Name);
        // Until every duplicate is gone the next write searches again, however this one ends.
        write.Cards[card.Type] = new ICloudCardState(ICloudCardStates.Ok, hits.Count, removed, createdAt, others.Count > 0);
        if (others.Count == 0) return null;

        var batch = others.Take(RemovalsPerWrite).ToList();
        var left = others.Count - batch.Count;
        var removedNow = 0;
        DavReply? stopped = null;
        foreach (var other in batch)
        {
            if (other.ETag is null)
            {
                left++;
                continue;
            }
            if (removedNow > 0 && RemovalSpacing > TimeSpan.Zero) await Task.Delay(RemovalSpacing, _time, ct);
            // The version read whole in the listing is the only one removed.
            var gone = await _dav.DeleteCardAsync(other.Href, write.Book, other.ETag, credentials, ct);
            if (gone.Success)
            {
                removedNow++;
                write.Cards[card.Type] = write.Cards[card.Type] with { RemovedDuplicates = removed + removedNow };
            }
            else if (gone.Outcome == DavOutcome.Ok && gone.Status == 404) { }
            else if (gone.Outcome == DavOutcome.Ok) left++;
            else
            {
                stopped = gone;
                left++;
                break;
            }
        }
        if (removedNow > 0)
            _log.LogInformation("Removed {Count} duplicate {Type} contact cards for {Device}", removedNow, card.Type, write.DeviceId);
        // Duplicates iCloud will not remove are not searched for on every write.
        if (removedNow == 0 && stopped is null && left > 0) mem.CleanupRecheckAt = write.Now + HoldRecheck;
        write.Cards[card.Type] = write.Cards[card.Type] with { CleanupPending = left > 0 || stopped is not null };
        return stopped;
    }

    /// <summary>
    /// Puts the photo into the card at <paramref name="href"/>, over the version last read; a card
    /// changed meanwhile (412) is read again and written once more. A card read is checked for
    /// its UID and, when <paramref name="name"/> is given, for the name. Null when written; a reply
    /// with status 404 when the card is gone, has another UID or is named otherwise.
    /// </summary>
    private async Task<DavReply?> UpdateAsync(Write write, Uri href, string uid, string? name, byte[] png, CardMemory mem,
        CancellationToken ct)
    {
        var credentials = write.Account.Credentials;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (mem.Body is null || mem.ETag is null)
            {
                var read = await _dav.GetCardAsync(href, write.Book, credentials, ct);
                if (read.Outcome != DavOutcome.Ok) return read;
                if (read.Status == 404) return read;
                if (read.Status != 200 || read.Body is null || read.ETag is null)
                    return new DavReply(DavOutcome.Unexpected, read.Status, Problem: $"GET answered {read.Status}");
                if (uid.Length > 0 && VCard.Uid(read.Body) != uid)
                    return new DavReply(DavOutcome.Ok, 404, Problem: "the card has another UID");
                if (name is not null && !VCard.IsNamed(read.Body, name))
                    return new DavReply(DavOutcome.Ok, 404, Problem: "the card is named otherwise");
                mem.Body = read.Body;
                mem.ETag = read.ETag;
            }

            string updated;
            try
            {
                updated = VCard.WithPhoto(mem.Body, png);
            }
            catch (FormatException)
            {
                mem.Body = null;
                return new DavReply(DavOutcome.Unexpected, Problem: "the card is not a vCard");
            }
            var put = await _dav.PutCardAsync(href, write.Book, updated, mem.ETag, false, credentials, ct);
            if (put.Success)
            {
                mem.Body = put.ETag is null ? null : updated;
                mem.ETag = put.ETag;
                mem.Photo = Convert.ToBase64String(png);
                return null;
            }
            mem.Body = null;
            mem.ETag = null;
            if (put.Outcome == DavOutcome.Ok && put.Status == 412) continue;
            if (put.Outcome == DavOutcome.Ok && put.Status == 404) return put;
            return Failed(put, "writing the card");
        }
        return new DavReply(DavOutcome.Unexpected, 412, Problem: "the card changed twice while it was written");
    }

    /// A listing that failed concerns the address book, so it backs off the device, whatever its kind.
    private static DavReply ListingFailed(CardListing listing) =>
        new(listing.Outcome == DavOutcome.Unexpected ? DavOutcome.Unreachable : listing.Outcome, listing.Status,
            RetryAfter: listing.RetryAfter, Problem: listing.Problem);

    private static DavReply Failed(DavReply reply, string what) =>
        reply.Outcome == DavOutcome.Ok
            ? new DavReply(DavOutcome.Unexpected, reply.Status, Problem: $"{what} answered {reply.Status}")
            : reply;

    /// <summary>
    /// Runs the job's calendar part, when it asks for one, within its own <see cref="WriteBudget"/>:
    /// whatever it meets is its own, so it never keeps the cards' result from being recorded. A
    /// failure is returned for the status; a 401 concerns the whole device.
    /// </summary>
    private async Task<DavReply?> CalendarStepAsync(Write write, ContactJob job, CancellationTokenSource running)
    {
        if (!CalendarDue(job, write.Memory, write.Now)) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(running.Token);
        budget.CancelAfter(WriteBudgetLimit);
        try
        {
            return await CalendarAsync(write, job, budget.Token);
        }
        catch (OperationCanceledException) when (!running.IsCancellationRequested)
        {
            return CalendarFailed(write, new DavReply(DavOutcome.Unreachable, Problem: "the write took too long"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The message can carry an address; the type is enough to follow it up.
            _log.LogWarning("Calendar write for {Device} failed: {Error}", write.DeviceId, ex.GetType().Name);
            return CalendarFailed(write, new DavReply(DavOutcome.Unexpected, Problem: ex.GetType().Name));
        }
    }

    /// <summary>
    /// Removes the event when the job says so, or writes the reading's event to the calendar
    /// chosen: found by its title among the account's writable event calendars, once, and again
    /// when the title changes or the calendar is gone (404). A calendar not found, found more than
    /// once is recorded as such and held for <see cref="CalendarRecheck"/>; one not chosen or not in
    /// iCloud is recorded until the next reading or setting. Either way the event the hub wrote
    /// before is removed. A write iCloud refuses is recorded as an error; after a 403 the calendar
    /// is looked for again. Null when done, else the failure.
    /// </summary>
    private async Task<DavReply?> CalendarAsync(Write write, ContactJob job, CancellationToken ct)
    {
        var cal = write.Memory.Calendar;
        var stored = write.Account.CalendarRef ?? new ICloudCalendarRef();
        var state = write.Account.Calendar;

        if (job.CalendarGone || job.Calendar is not { Stale: false } entry)
        {
            var (left, gone) = await RemoveEventAsync(write, stored, ct);
            await SaveCalendarAsync(write, state, left, false);
            return gone is { Outcome: DavOutcome.Unauthorized } ? gone : null;
        }

        if (entry.Title is null || !entry.ICloud)
            return await HoldCalendarAsync(write, entry, stored,
                new ICloudCalendarState(entry.Title is null ? ICloudCalendarStates.NotFound : ICloudCalendarStates.NotICloud, 0), false, ct);

        var matches = state?.Matches ?? 1;
        var calendar = stored.Title == entry.Title && Address(stored.Home) is { } knownHome &&
                       Address(stored.Calendar) is { } known && ICloudDavClient.IsInBook(known, knownHome)
            ? known
            : null;
        for (var attempt = 0; ; attempt++)
        {
            if (calendar is null)
            {
                var (found, count, home, failure) = await FindCalendarAsync(write, stored, entry.Title, ct);
                stored = stored with { Home = home?.AbsoluteUri };
                if (failure is not null)
                {
                    await SaveCalendarAsync(write, state, stored, false);
                    return CalendarFailed(write, failure);
                }
                if (found is null)
                    return await HoldCalendarAsync(write, entry, stored,
                        new ICloudCalendarState(count == 0 ? ICloudCalendarStates.NotFound : ICloudCalendarStates.Ambiguous, count), true, ct);
                if (Address(stored.Event) is { } before && !ICloudDavClient.IsInBook(before, found))
                {
                    // The event the hub wrote to the calendar chosen before.
                    (stored, var gone) = await RemoveEventAsync(write, stored, ct);
                    if (gone is { Outcome: DavOutcome.Unauthorized }) return gone;
                }
                stored = stored with { Calendar = found.AbsoluteUri, Title = entry.Title };
                calendar = found;
                matches = 1;
            }

            var href = new Uri(calendar, ICalendar.ResourceName(write.DeviceId));
            var ics = ICalendar.Event(ICalendar.Uid(write.DeviceId), entry.Summary, entry.Start, entry.End, entry.Zone, write.Now);
            var put = await _dav.PutEventAsync(href, calendar, ics, write.Account.Credentials, ct);
            if (put.Success)
            {
                cal.Fingerprint = entry.Fingerprint;
                cal.WrittenAt = write.Now;
                cal.WrittenReadingAt = write.ReadingAt;
                cal.HoldUntil = null;
                cal.WaitUntil = null;
                cal.BackoffStep = 0;
                cal.TransportRetried = false;
                if (state?.State != ICloudCalendarStates.Ok)
                    _log.LogInformation("Calendar event written for {Device}", write.DeviceId);
                await SaveCalendarAsync(write, new ICloudCalendarState(ICloudCalendarStates.Ok, matches),
                    stored with { Event = href.AbsoluteUri }, true);
                return null;
            }
            if (put is { Outcome: DavOutcome.Ok, Status: 404 } && attempt == 0)
            {
                // The calendar is gone, and the event with it: it is looked for again.
                stored = stored with { Calendar = null, Event = null };
                calendar = null;
                continue;
            }
            if (put.Outcome == DavOutcome.Ok)
            {
                // iCloud refused the event; after a 403 the calendar may be read-only, so it is looked for again.
                if (put.Status == 403) stored = stored with { Title = null };
                state = new ICloudCalendarState(ICloudCalendarStates.Error, matches);
            }
            await SaveCalendarAsync(write, state, stored, false);
            return CalendarFailed(write, Failed(put, "writing the event"));
        }
    }

    /// <summary>
    /// Records that the calendar chosen cannot be written and removes the event the hub wrote
    /// before. With <paramref name="hold"/> the calendar is left alone until the choice changes,
    /// the device's settings arrive or <see cref="CalendarRecheck"/> has passed; without, until the
    /// next reading or setting.
    /// </summary>
    private async Task<DavReply?> HoldCalendarAsync(Write write, CalendarEntry entry, ICloudCalendarRef stored,
        ICloudCalendarState state, bool hold, CancellationToken ct)
    {
        var (left, gone) = await RemoveEventAsync(write, stored, ct);
        if (gone is { Outcome: DavOutcome.Unauthorized }) return gone;
        var cal = write.Memory.Calendar;
        if (hold)
        {
            cal.HoldUntil = write.Now + CalendarRecheck;
            cal.HeldKey = entry.CalendarKey;
            cal.Fingerprint = null;
        }
        else cal.Fingerprint = entry.Fingerprint;
        if (write.Account.Calendar?.State != state.State)
            _log.LogInformation("Calendar for {Device} not written: {State} ({Matches} matches)", write.DeviceId, state.State,
                state.Matches);
        left = left with { Calendar = null, Title = null };
        if (write.Account.Calendar != state || write.Account.CalendarRef != left) await SaveCalendarAsync(write, state, left, false);
        return null;
    }

    /// <summary>
    /// Lets the next job look for the device's calendar at once: its settings arrived, and with
    /// them perhaps a calendar created or renamed in iCloud.
    /// </summary>
    public void ReleaseCalendarHold(Guid deviceId)
    {
        if (!_memory.TryGetValue(deviceId, out var memory)) return;
        memory.Calendar.HoldUntil = null;
        memory.Calendar.Fingerprint = null;
    }

    /// <summary>
    /// A 401 from the calendar while a card was written with the same credentials in this job is
    /// the calendar's own: it is recorded as an error and backs off the calendar alone. Any other
    /// 401 is returned, to count for the device.
    /// </summary>
    private async Task<DavReply?> CalendarRefusedAsync(Write write, ContactJob job, DavReply? calendar)
    {
        if (calendar is not { Outcome: DavOutcome.Unauthorized } || job.Cards.Count == 0 || !write.Wrote) return calendar;
        CalendarFailed(write, new DavReply(DavOutcome.Unexpected, 401, Problem: "iCloud answered 401 for the calendar"));
        await SaveCalendarAsync(write, new ICloudCalendarState(ICloudCalendarStates.Error, write.Account.Calendar?.Matches ?? 0),
            write.Account.CalendarRef ?? new ICloudCalendarRef(), false);
        return null;
    }

    /// <summary>
    /// The writable event calendar whose name is <paramref name="title"/>, with how many there
    /// are, from a listing of the calendar home, which is discovered first when none is known; or
    /// the failure. A known home that is gone is discovered again the next time.
    /// </summary>
    private async Task<(Uri? Calendar, int Matches, Uri? Home, DavReply? Failure)> FindCalendarAsync(Write write,
        ICloudCalendarRef stored, string title, CancellationToken ct)
    {
        var credentials = write.Account.Credentials;
        var home = Address(stored.Home) is { } known && ICloudDavClient.IsAllowed(known) ? known : null;
        if (home is null)
        {
            var found = await _dav.DiscoverCalendarHomeAsync(credentials, ct);
            if (found.Home is not { } discovered)
                return (null, 0, null, new DavReply(found.Outcome == DavOutcome.Ok ? DavOutcome.Unexpected : found.Outcome,
                    Problem: found.Problem));
            home = discovered;
        }
        var listing = await _dav.ListCalendarsAsync(home, credentials, ct);
        if (listing.Outcome != DavOutcome.Ok)
            return (null, 0, listing.Status is 404 or 410 ? null : home,
                new DavReply(listing.Outcome, listing.Status, RetryAfter: listing.RetryAfter, Problem: listing.Problem));
        var hits = listing.Calendars.Where(c => c.Events && c.Writable && c.Name == title).ToList();
        return (hits.Count == 1 ? hits[0].Href : null, hits.Count, home, null);
    }

    /// <summary>
    /// Removes the hub's event, in one attempt: whatever iCloud answers, the event is forgotten,
    /// since it ends by itself when its reading turns stale. The failure, if any, is returned.
    /// </summary>
    private async Task<(ICloudCalendarRef Left, DavReply? Failure)> RemoveEventAsync(Write write, ICloudCalendarRef stored,
        CancellationToken ct)
    {
        if (Address(stored.Event) is not { } href) return (stored with { Event = null }, null);
        DavReply? failure = null;
        if (Address(stored.Calendar) is { } calendar)
        {
            var gone = await _dav.DeleteEventAsync(href, calendar, write.Account.Credentials, ct);
            if (!gone.Success && gone is not { Outcome: DavOutcome.Ok, Status: 404 or 410 })
            {
                failure = gone;
                _log.LogWarning("Calendar event for {Device} not removed ({Problem})", write.DeviceId,
                    gone.Problem ?? $"status {gone.Status}");
            }
        }
        write.Memory.Calendar.Fingerprint = null;
        return (stored with { Event = null }, failure);
    }

    /// A refused or failed calendar write backs the calendar off: once after <see cref="TransportRetry"/>
    /// for a timeout or a failed connection, else as <see cref="Backoff"/> or Retry-After. A 401 is the device's.
    private DavReply CalendarFailed(Write write, DavReply failure)
    {
        if (failure.Outcome == DavOutcome.Unauthorized) return failure;
        var cal = write.Memory.Calendar;
        TimeSpan wait;
        if (failure.Outcome == DavOutcome.Unreachable && failure.Status == 0 && !cal.TransportRetried)
        {
            cal.TransportRetried = true;
            wait = TransportRetry;
        }
        else
        {
            wait = Backoff[Math.Min(cal.BackoffStep, Backoff.Length - 1)];
            if (failure.RetryAfter > wait) wait = failure.RetryAfter.Value;
            cal.BackoffStep++;
        }
        cal.WaitUntil = write.Now + wait;
        _log.LogWarning("Calendar write for {Device} failed ({Problem}); next try in {Wait} s",
            write.DeviceId, failure.Problem ?? $"status {failure.Status}", (int)wait.TotalSeconds);
        return failure;
    }

    private async Task SaveCalendarAsync(Write write, ICloudCalendarState? state, ICloudCalendarRef stored, bool wrote)
    {
        write.Memory.Calendar.HasEvent = stored.Event is not null;
        await _store.SaveICloudCalendarAsync(write.DeviceId, write.Account.Generation, state, stored, wrote);
    }

    private static Uri? Address(string? text) => Uri.TryCreate(text, UriKind.Absolute, out var uri) ? uri : null;

    /// <summary>
    /// Gives the stale image to each card no job has asked for in <see cref="IdleStale"/> (contact
    /// turned off, the feature missing from the app's report, a card type dropped), but only over
    /// the version the hub wrote itself: the version it cached, or else a card read now whose
    /// photo is still the hub's last image. A 412 or another photo means the app or someone else
    /// wrote the card since, and it is left as it is. This runs on what this hub instance knows
    /// since it started: a card written before a restart is not swept. A device in backoff is
    /// skipped, and a failure backs it off. Devices with no job for <see cref="ForgetAfter"/> are forgotten.
    /// </summary>
    internal async Task SweepAsync(CancellationToken ct)
    {
        var now = UtcNow;
        foreach (var (deviceId, memory) in _memory)
        {
            if (now - memory.LastJobAt >= ForgetAfter && memory.Running is null)
            {
                _memory.TryRemove(deviceId, out _);
                if (_gates.TryGetValue(deviceId, out var idleGate) && idleGate.CurrentCount == 1)
                    _gates.TryRemove(new KeyValuePair<Guid, SemaphoreSlim>(deviceId, idleGate));
                continue;
            }
            var idle = memory.Cards
                .Where(c => c.Value.AskedAt is { } asked && now - asked >= IdleStale && !c.Value.WrittenStale &&
                            c.Value.Fingerprint is not null && c.Value.Photo is not null)
                .ToList();
            if (idle.Count == 0 || memory.Generation is not { } generation || memory.WaitUntil > now) continue;

            var gate = _gates.GetOrAdd(deviceId, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(0, ct)) continue;
            using var running = CancellationTokenSource.CreateLinkedTokenSource(ct);
            running.CancelAfter(WriteBudgetLimit);
            memory.Running = running;
            try
            {
                if (await _store.ICloudAccountAsync(deviceId) is not { Endpoints.AddressBook: var book } account ||
                    account.Generation != generation || account.Status == ICloudStatus.Unauthorized ||
                    account.Refs is not { } refs)
                    continue;
                foreach (var (type, mem) in idle)
                {
                    if (!refs.TryGetValue(type, out var known) || !Uri.TryCreate(known.Href, UriKind.Absolute, out var href)) continue;
                    if (mem.Body is null || mem.ETag is null)
                    {
                        var read = await _dav.GetCardAsync(href, book, account.Credentials, running.Token);
                        if (read.Outcome != DavOutcome.Ok)
                        {
                            SweepFailed(memory, now);
                            break;
                        }
                        if (read is not { Status: 200, Body: { } body, ETag: { } etag } || PhotoOf(body) != mem.Photo)
                        {
                            mem.WrittenStale = true;
                            continue;
                        }
                        mem.Body = body;
                        mem.ETag = etag;
                    }
                    var time = memory.LastJob?.Cards.FirstOrDefault(c => c.Type == type)?.Frame.Time ?? "";
                    var stale = _renderer.Png(new ContactFrame("", [], 0, 0, 0, time, true));
                    var updated = VCard.WithPhoto(mem.Body, stale);
                    var put = await _dav.PutCardAsync(href, book, updated, mem.ETag, false, account.Credentials, running.Token);
                    if (put.Outcome != DavOutcome.Ok)
                    {
                        SweepFailed(memory, now);
                        break;
                    }
                    memory.BackoffStep = 0;
                    mem.WrittenStale = true;
                    mem.Fingerprint = null;
                    mem.Photo = put.Success ? Convert.ToBase64String(stale) : null;
                    mem.Body = put.Success && put.ETag is not null ? updated : null;
                    mem.ETag = put.Success ? put.ETag : null;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            finally
            {
                memory.Running = null;
                gate.Release();
            }
        }
    }

    private static void SweepFailed(DeviceMemory memory, DateTime now)
    {
        memory.WaitUntil = now + Backoff[Math.Min(memory.BackoffStep, Backoff.Length - 1)];
        memory.BackoffStep++;
    }

    /// The base64 of the card's photo.
    private static string? PhotoOf(string card) =>
        VCard.Unfold(card).FirstOrDefault(l => l.StartsWith("PHOTO", StringComparison.OrdinalIgnoreCase)) is { } line &&
        line.IndexOf(':', StringComparison.Ordinal) is var colon and >= 0
            ? line[(colon + 1)..]
            : null;

    /// <summary>
    /// Writes stale images to the device's known cards, in parallel within <paramref name="limit"/>
    /// and ignoring failures, then runs <paramref name="remove"/>. A write running for the device
    /// is cancelled first and both run under the device's gate, so no image with a value lands
    /// after the stale ones. The gate is this instance's: a removal served by another hub instance
    /// than the one running the engine does not stop that instance's write, which then records
    /// nothing, its generation being gone. The images keep the time of the last reading written.
    /// </summary>
    public async Task<T> WriteStaleThenAsync<T>(Guid deviceId, TimeSpan limit, Func<Task<T>> remove)
    {
        if (_memory.TryGetValue(deviceId, out var running) && running.Running is { } write)
        {
            try
            {
                await write.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        var gate = _gates.GetOrAdd(deviceId, _ => new SemaphoreSlim(1, 1));
        using var deadline = new CancellationTokenSource(limit);
        var held = false;
        try
        {
            held = await gate.WaitAsync(limit);
            if (held) await WriteStaleAsync(deviceId, deadline.Token);
            else _log.LogWarning("Stale contact images and the calendar event for {Device} were not handled: a write was still running", deviceId);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Stale contact images and the calendar event for {Device} were not handled: {Error}", deviceId, ex.GetType().Name);
        }
        try
        {
            var result = await remove();
            _memory.TryRemove(deviceId, out _);
            _pending.TryRemove(deviceId, out _);
            return result;
        }
        finally
        {
            if (held)
            {
                gate.Release();
                _gates.TryRemove(new KeyValuePair<Guid, SemaphoreSlim>(deviceId, gate));
            }
        }
    }

    /// The cards' stale images and the event's removal, side by side.
    private async Task WriteStaleAsync(Guid deviceId, CancellationToken ct)
    {
        if (await _store.ICloudAccountAsync(deviceId) is not { Status: not ICloudStatus.Unauthorized, Endpoints.AddressBook: var book } account)
            return;
        var last = _memory.TryGetValue(deviceId, out var memory) ? memory.LastJob : null;
        var write = new Write(deviceId, account, book, new DeviceMemory(), [], [], UtcNow, UtcNow);
        var cards = (account.Refs ?? new Dictionary<string, ICloudCardRef>()).Select(async entry =>
        {
            if (!Uri.TryCreate(entry.Value.Href, UriKind.Absolute, out var href)) return;
            var time = last?.Cards.FirstOrDefault(c => c.Type == entry.Key)?.Frame.Time ?? "";
            var png = _renderer.Png(new ContactFrame("", [], 0, 0, 0, time, true));
            await UpdateAsync(write, href, entry.Value.Uid, entry.Value.Name, png, new CardMemory(), ct);
        });
        var calendar = account.CalendarRef is { Event: not null } stored ? RemoveEventAsync(write, stored, ct) : null;
        await Task.WhenAll(calendar is null ? cards : cards.Append(calendar));
    }
}
