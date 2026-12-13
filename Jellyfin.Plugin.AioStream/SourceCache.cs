using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// Serves a stream's bytes with the start and the end of the file kept in memory.
/// </summary>
/// <remarks>
/// Opening a file (ffprobe, ffmpeg, the browser) reads its start and, for MKV, jumps to the seek index
/// at the end before going to the position wanted. Releases with many subtitle tracks carry megabytes
/// of fonts at the start, so without this every start, seek and track change downloads them again,
/// and each request to a debrid server costs a second or more before data arrives. ffmpeg reads
/// through a private loopback address (<see cref="LocalUrl"/>); the browser's relay uses
/// <see cref="SendAsync"/> directly.
/// </remarks>
public sealed class SourceCache : IDisposable
{
    private const int HeadMax = 32 * 1024 * 1024;
    private const int LeadMax = 6 * 1024 * 1024;
    private const int TailMax = 4 * 1024 * 1024;
    private const int TailSlack = 256 * 1024;
    private const int TailWarm = 1024 * 1024;
    private const int Chunk = 1024 * 1024;
    private const int MaxEntries = 4;
    private const int Prefetch = 2 * 1024 * 1024;
    private const long MinSourceBytes = 8 * 1024 * 1024;

    private static readonly HttpClient Hops = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static readonly Regex RangeHeader = new(@"^\s*bytes\s*=\s*(\d*)\s*-\s*(\d*)\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private readonly TicketStore _tickets;
    private readonly ILogger<SourceCache> _log;
    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly string _secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    private readonly object _startLock = new();
    private readonly object _evictLock = new();

    /// <summary>An entry not read for this long may be dropped once more than <see cref="MaxEntries"/> are kept.</summary>
    private static readonly TimeSpan EvictAfterIdle = TimeSpan.FromSeconds(30);

    /// <summary>How often a relay whose source stopped part way asks it again for the rest (each time from where it got to).</summary>
    private const int MaxResumes = 4;
    private readonly CancellationTokenSource _stop = new();
    private TcpListener? _listener;
    private int _port;

    public SourceCache(TicketStore tickets, ILogger<SourceCache> log)
    {
        _tickets = tickets;
        _log = log;
    }

    /// <summary>Writes the response's status and headers once the size is known.</summary>
    /// <param name="size">Total size of the file.</param>
    /// <param name="start">First byte sent.</param>
    /// <param name="end">Last byte sent (inclusive).</param>
    /// <param name="contentType">The source's content type, if it gave one.</param>
    public delegate Task HeaderWriter(long size, long start, long end, string? contentType);

    /// <summary>A loopback address ffmpeg can read the stream from, seekable, with the cache in front.</summary>
    public string LocalUrl(StreamTicket ticket)
    {
        EnsureListening();
        return $"http://127.0.0.1:{_port.ToString(CultureInfo.InvariantCulture)}/{_secret}/{ticket.Id}";
    }

    /// <summary>
    /// Sends bytes <paramref name="start"/> to <paramref name="end"/> (or the end of the file) to <paramref name="body"/>.
    /// Returns 0 once sent (or once the client went away), otherwise an HTTP status for an error that
    /// happened before <paramref name="headers"/> was called (416 or 502).
    /// </summary>
    public Task<int> SendAsync(StreamTicket ticket, long start, long? end, bool headOnly, HeaderWriter headers, Stream body, CancellationToken ct)
        => SendAsync(ticket, start, end, headOnly, headers, body, false, ct);

    /// <summary>
    /// Starts fetching the end of the file in the background as soon as its size is known: MKV keeps its seek
    /// index there, and every resume, seek or subtitle read from the middle needs it. Called when a file is
    /// probed, so that wait overlaps the probe's own instead of following it.
    /// </summary>
    public void WarmTail(StreamTicket ticket)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                Entry e = EntryFor(ticket);
                for (int i = 0; i < 150 && Volatile.Read(ref e.Size) < 0; i++)
                {
                    await Task.Delay(100, _stop.Token).ConfigureAwait(false);
                }

                long size = Volatile.Read(ref e.Size);
                lock (e.Gate)
                {
                    if (size < 2 * TailMax || e.Tail != null || e.TailLoading != null)
                    {
                        return;
                    }
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                cts.CancelAfter(TimeSpan.FromSeconds(60));
                await SendAsync(ticket, size - TailWarm, null, false, NoHeaders, Stream.Null, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException or ObjectDisposedException)
            {
                // Only a head start: the readers fetch it themselves otherwise.
            }
        });
    }

    private async Task<int> SendAsync(StreamTicket ticket, long start, long? end, bool headOnly, HeaderWriter headers, Stream body, bool waited, CancellationToken ct)
    {
        Entry e = EntryFor(ticket);
        long size = Volatile.Read(ref e.Size);
        if (size >= 0)
        {
            if (start >= size)
            {
                return 416;
            }

            long last = Math.Min(end ?? size - 1, size - 1);
            byte[]? tail;
            long tailStart;
            lock (e.Gate)
            {
                tail = e.Tail;
                tailStart = e.TailStart;
            }

            // ffmpeg is shown the attachments as Void (see AttachmentHider) and skips them, landing at (or just
            // before) their end: whatever of them it's sent is zeros rather than downloaded.
            long hiddenEnd = !headOnly && body is AttachmentHider hider ? hider.HiddenEnd(start) : -1;
            if (hiddenEnd > start)
            {
                await headers(size, start, last, e.ContentType).ConfigureAwait(false);
                await SendZerosAsync(body, Math.Min(hiddenEnd, last + 1) - start, ct).ConfigureAwait(false);
                return hiddenEnd > last ? 0 : await SendAsync(ticket, hiddenEnd, end, false, NoHeaders, body, waited, ct).ConfigureAwait(false);
            }

            // The file's start, or (for ffmpeg) the video right after the hidden attachments.
            Region? region = start < e.Head.End ? e.Head
                : body is AttachmentHider && e.Lead is Region lead && start >= lead.Start && start < lead.End ? lead
                : null;
            long cachedEnd = region?.End ?? 0;
            if ((region != null && last < cachedEnd) || (tail != null && start >= tailStart))
            {
                await headers(size, start, last, e.ContentType).ConfigureAwait(false);
                if (!headOnly)
                {
                    await (region != null && last < cachedEnd
                        ? SendRegionAsync(e, region, start, last, body, ct)
                        : SendTailAsync(tail!, tailStart, start, last, body, ct)).ConfigureAwait(false);
                }

                return 0;
            }

            if (headOnly)
            {
                await headers(size, start, last, e.ContentType).ConfigureAwait(false);
                return 0;
            }

            if (region != null)
            {
                // The cached start ends inside hidden attachments: the rest of them is zeros (above).
                bool intoHidden = body is AttachmentHider h && h.HiddenEnd(cachedEnd) > cachedEnd;

                // The part we have goes first. The rest is requested only once the reader gets near its end:
                // readers that wanted just the header (and then jump to the index) cost no request.
                Task<Upstream?>? rest = null;
                try
                {
                    await headers(size, start, last, e.ContentType).ConfigureAwait(false);
                    for (long pos = start; pos < cachedEnd;)
                    {
                        if (rest == null && !intoHidden && cachedEnd - pos <= Prefetch)
                        {
                            rest = OpenAsync(ticket, e, cachedEnd, last, ct);
                        }

                        long to = Math.Min(cachedEnd - 1, pos + Chunk - 1);
                        await SendRegionAsync(e, region, pos, to, body, ct).ConfigureAwait(false);
                        pos = to + 1;
                    }

                    if (intoHidden)
                    {
                        return await SendAsync(ticket, cachedEnd, end, false, NoHeaders, body, waited, ct).ConfigureAwait(false);
                    }

                    rest ??= OpenAsync(ticket, e, cachedEnd, last, ct);
                }
                catch
                {
                    _ = rest?.ContinueWith(t => t.Result?.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                    throw;
                }

                using Upstream? up = await rest.ConfigureAwait(false);
                if (up != null)
                {
                    await RelayAsync(ticket, e, up, cachedEnd, cachedEnd, last, body, ct).ConfigureAwait(false);
                }

                return 0;
            }
        }

        // A read near the end (the MKV index) also fetches a little before it, so the next reader of the index,
        // which may start a few bytes earlier, finds it all in the cache. Not the whole last TailMax: on a slow
        // source every extra MB is a second before seeking works.
        bool tailRead = size >= 0 && end is null && start > size - TailMax;
        long fetchFrom = tailRead ? Math.Max(0, Math.Max(size - TailMax, start - TailSlack)) : start;

        // Another reader is already fetching the end (WarmTail, or the keyframe lookup next to a subtitle
        // read): wait for that rather than paying for a second request, then use the cache.
        TaskCompletionSource? mine = null;
        if (tailRead && !waited)
        {
            Task? other;
            lock (e.Gate)
            {
                other = e.TailLoading;
                if (other == null)
                {
                    mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    e.TailLoading = mine.Task;
                }
            }

            if (other != null)
            {
                try
                {
                    await other.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }

                return await SendAsync(ticket, start, end, headOnly, headers, body, true, ct).ConfigureAwait(false);
            }
        }

        try
        {
            return await FetchAsync(ticket, e, fetchFrom, start, end, headOnly, headers, body, ct).ConfigureAwait(false);
        }
        finally
        {
            if (mine != null)
            {
                lock (e.Gate)
                {
                    if (e.TailLoading == mine.Task)
                    {
                        e.TailLoading = null;
                    }
                }

                mine.TrySetResult();
            }
        }
    }

    /// <summary>Requests the source from <paramref name="fetchFrom"/> and relays it from <paramref name="start"/>.</summary>
    private async Task<int> FetchAsync(StreamTicket ticket, Entry e, long fetchFrom, long start, long? end, bool headOnly, HeaderWriter headers, Stream body, CancellationToken ct)
    {
        long size;
        using (Upstream? up = await OpenAsync(ticket, e, fetchFrom, end, ct).ConfigureAwait(false))
        {
            if (up == null)
            {
                return 502;
            }

            size = Volatile.Read(ref e.Size);
            if (size < 0)
            {
                return 502;
            }

            if (start >= size)
            {
                return 416;
            }

            long last = Math.Min(end ?? size - 1, size - 1);
            await headers(size, start, last, e.ContentType).ConfigureAwait(false);
            if (!headOnly)
            {
                await RelayAsync(ticket, e, up, fetchFrom, start, last, body, ct).ConfigureAwait(false);
            }
        }

        return 0;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener?.Stop();
        _stop.Dispose();
    }

    /// <summary>For a request that continues one whose status and headers were already written.</summary>
    private static Task NoHeaders(long size, long start, long end, string? contentType) => Task.CompletedTask;

    private static async Task SendZerosAsync(Stream body, long count, CancellationToken ct)
    {
        byte[] zeros = new byte[64 * 1024];
        while (count > 0)
        {
            int n = (int)Math.Min(zeros.Length, count);
            await body.WriteAsync(zeros.AsMemory(0, n), ct).ConfigureAwait(false);
            count -= n;
        }

        await body.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task SendTailAsync(byte[] tail, long tailStart, long start, long last, Stream body, CancellationToken ct)
    {
        for (long pos = start; pos <= last;)
        {
            int n = (int)Math.Min(Chunk, last - pos + 1);
            await body.WriteAsync(tail.AsMemory((int)(pos - tailStart), n), ct).ConfigureAwait(false);
            pos += n;
        }

        await body.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task SendRegionAsync(Entry e, Region region, long start, long last, Stream body, CancellationToken ct)
    {
        for (long pos = start; pos <= last;)
        {
            long rel = pos - region.Start;
            byte[] chunk;
            lock (e.Gate)
            {
                chunk = region.Chunks[(int)(rel / Chunk)];
            }

            int offset = (int)(rel % Chunk);
            var piece = chunk.AsMemory(offset, (int)Math.Min(Chunk - offset, last - pos + 1));
            await body.WriteAsync(piece, ct).ConfigureAwait(false);
            pos += piece.Length;
        }

        await body.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits, up to <paramref name="max"/>, until another reader (the probe) has brought the first
    /// <paramref name="bytes"/> of the file into the cache, so reading them costs no request of its own.
    /// Gives up early once that reader has stopped reading the start, or the source failed.
    /// </summary>
    public async Task WaitForHeadAsync(StreamTicket ticket, int bytes, TimeSpan max, CancellationToken ct)
    {
        Entry e = EntryFor(ticket);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long seen = -1;
        TimeSpan grew = TimeSpan.Zero;
        while (clock.Elapsed < max && e.Error == null)
        {
            long have = e.Head.End, size = Volatile.Read(ref e.Size);
            if (have >= bytes || (size >= 0 && have >= size))
            {
                return;
            }

            // ffmpeg skips attachments at the start (AttachmentHider), so the probe brings the start only up to
            // them: everything before them (and their header) is all a reader of the index needs from there.
            if (e.Layout is { Patch: not null } layout && have >= layout.At + 16)
            {
                return;
            }

            if (have != seen)
            {
                seen = have;
                grew = clock.Elapsed;
            }
            else if (have > 0 && clock.Elapsed - grew > TimeSpan.FromSeconds(1))
            {
                return; // the reader moved on: the rest is read on its own
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    /// <summary>How much of the start of the file is in memory already (0 if none).</summary>
    public int CachedHeadLength(StreamTicket ticket)
        => _entries.TryGetValue(ticket.Id, out Entry? e) ? (int)Math.Min(int.MaxValue, e.Head.End) : 0;

    /// <summary>Why the source couldn't be read last time, if it couldn't.</summary>
    public string? ErrorFor(StreamTicket ticket) => _entries.TryGetValue(ticket.Id, out Entry? e) ? e.Error : null;

    /// <summary>The file's size once any read has learned it, else -1.</summary>
    public long SizeOf(StreamTicket ticket) => _entries.TryGetValue(ticket.Id, out Entry? e) ? Volatile.Read(ref e.Size) : -1;

    /// <summary>
    /// Bytes <paramref name="start"/> to <paramref name="start"/> + <paramref name="length"/> (fewer at the end of
    /// the file, none past it), through the cache: the start and end of the file usually cost no request.
    /// </summary>
    public async Task<byte[]> ReadAsync(StreamTicket ticket, long start, int length, CancellationToken ct)
    {
        if (length <= 0)
        {
            return [];
        }

        // The end of the file is being fetched already (WarmTail, during the probe): a read of the MKV index
        // there waits for it and then comes from the cache, rather than paying for a request of its own.
        if (_entries.TryGetValue(ticket.Id, out Entry? e))
        {
            Task? loading;
            lock (e.Gate)
            {
                loading = e.TailLoading;
            }

            long size = Volatile.Read(ref e.Size);
            if (loading != null && size >= 0 && start >= size - TailMax)
            {
                try
                {
                    await loading.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }
        }

        using var buffer = new MemoryStream(Math.Min(length, 4 * 1024 * 1024));
        int status = await SendAsync(ticket, start, start + length - 1, false, NoHeaders, buffer, ct).ConfigureAwait(false);
        if (status == 416)
        {
            return [];
        }

        if (status != 0)
        {
            throw new HttpRequestException(ErrorFor(ticket) ?? "The stream couldn't be read.");
        }

        return buffer.ToArray();
    }

    /// <summary>Requests bytes from <paramref name="from"/> of the source; null if it can't be reached.</summary>
    /// <remarks>
    /// The first request follows AIOStreams' redirects itself and remembers where they end (debrid links
    /// stay valid for hours): resolving with a separate request would cost one more round trip.
    /// </remarks>
    private async Task<Upstream?> OpenAsync(StreamTicket ticket, Entry e, long from, long? to, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool known = attempt == 0 && ticket.ResolvedUrl != null && DateTime.UtcNow - ticket.ResolvedAt < TimeSpan.FromMinutes(45);
            string url = known ? ticket.ResolvedUrl! : ticket.Url;
            HttpRequestMessage? request = null;
            HttpResponseMessage? response = null;
            try
            {
                for (int hop = 0; hop < 8; hop++)
                {
                    request = new HttpRequestMessage(HttpMethod.Get, url);
                    TicketStore.AddHeaders(request, ticket.Headers);
                    request.Headers.Range = new RangeHeaderValue(from, to);
                    response = await Hops.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is Uri location)
                    {
                        Uri next = location.IsAbsoluteUri ? location : new Uri(new Uri(url), location);
                        response.Dispose();
                        request.Dispose();
                        response = null;
                        request = null;
                        if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                        {
                            break;
                        }

                        url = next.AbsoluteUri;
                        continue;
                    }

                    break;
                }
            }
            catch (HttpRequestException ex)
            {
                response?.Dispose();
                request?.Dispose();
                e.Error = ex.Message;
                _log.LogWarning("AIO Stream: stream request failed: {Message}", ex.Message);
                return null;
            }

            if (response == null || request == null)
            {
                request?.Dispose();
                e.Error = "The stream link kept redirecting.";
                _log.LogWarning("AIO Stream: source of {File} kept redirecting", ticket.Filename ?? "stream");
                return null;
            }

            int status = (int)response.StatusCode;
            if (status >= 300)
            {
                response.Dispose();
                request.Dispose();
                e.Error = $"The stream link answered {status}.";

                // Every read past what's cached ends here when the source refuses: without this line a refusal only
                // shows as ffmpeg's input ending early.
                _log.LogWarning(
                    "AIO Stream: source of {File} refused a read from {MB:0.0} MB with HTTP {Status} after {Seconds:0.00} s ({Link})",
                    ticket.Filename ?? "stream",
                    from / 1048576.0,
                    status,
                    clock.Elapsed.TotalSeconds,
                    known ? "the address the link led to before" : "the AIOStreams link");
                if (status == 416)
                {
                    return null;
                }

                continue; // the debrid link may have expired: resolve again once
            }

            var content = response.Content.Headers;
            long size = content.ContentRange?.Length
                        ?? (status == 200 ? content.ContentLength ?? -1 : -1);

            // AIOStreams answers a failed debrid lookup with a short clip of its own: kept, it would be played (and cached)
            // as the episode until the server restarts. shortcut: judged by size alone, lower MinSourceBytes if real sources this small turn up.
            if (size is >= 0 and < MinSourceBytes)
            {
                response.Dispose();
                request.Dispose();
                e.Error = $"The source sent a {size / 1024} KB clip instead of the video: AIOStreams couldn't get it from the debrid service. Try again or pick another source.";
                _log.LogWarning("AIO Stream: {File} answered with {KB} KB, not the video (an AIOStreams error clip)", ticket.Filename ?? "stream", size / 1024);
                return null;
            }

            ticket.ResolvedUrl = url;
            ticket.ResolvedAt = DateTime.UtcNow;
            e.Error = null;
            if (size >= 0)
            {
                Interlocked.CompareExchange(ref e.Size, size, -1);
            }

            string? type = content.ContentType?.MediaType;
            if (!string.IsNullOrEmpty(type))
            {
                e.ContentType = type;
            }

            // A source that ignores ranges sends the whole file: skip to the byte wanted.
            long skip = status == 200 ? from : 0;
            Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return new Upstream(request, response, stream, skip, ticket.Filename ?? "stream", clock);
        }

        return null;
    }

    /// <summary>
    /// Copies the source (which starts at byte <paramref name="from"/>) to the client from byte
    /// <paramref name="send"/>, keeping the file's start and end in the cache.
    /// </summary>
    private async Task RelayAsync(StreamTicket ticket, Entry e, Upstream up, long from, long send, long last, Stream body, CancellationToken ct)
    {
        byte[] buffer = new byte[128 * 1024];
        long size = Volatile.Read(ref e.Size);
        long pos = from;
        long skip = up.Skip;
        Upstream source = up;
        int resumes = 0;

        // Bytes of the last TailMax that pass through, kept if this request reaches the end of the file.
        long tailFrom = size > 0 ? Math.Max(from, size - TailMax) : long.MaxValue;
        byte[]? tail = last == size - 1 && tailFrom <= last ? new byte[last - tailFrom + 1] : null;
        try
        {
            while (pos <= last)
            {
                int want = (int)Math.Min(buffer.Length, skip > 0 ? skip : last - pos + 1);
                int read;
                try
                {
                    read = await source.Stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException && !ct.IsCancellationRequested)
                {
                    read = -1; // the source's connection broke
                }

                if (read <= 0)
                {
                    // The source stopped before the end of what was asked (debrid servers drop long connections):
                    // ask it again from here rather than end short, which players take as an error or the end.
                    if (size < 0 || resumes >= MaxResumes || ct.IsCancellationRequested)
                    {
                        break;
                    }

                    resumes++;
                    _log.LogInformation("AIO Stream: source of {File} stopped at {MB:0.0} MB; asking again from there ({N}/{Max})", up.Name, pos / 1048576.0, resumes, MaxResumes);
                    Upstream? again = await OpenAsync(ticket, e, pos, last, ct).ConfigureAwait(false);
                    if (again == null)
                    {
                        break;
                    }

                    if (!ReferenceEquals(source, up))
                    {
                        source.Dispose();
                    }

                    source = again;
                    skip = again.Skip;
                    continue;
                }

                e.Used = DateTime.UtcNow;

                if (skip > 0)
                {
                    skip -= read;
                    continue;
                }

                Keep(e, e.Head, pos, buffer, read);
                Keep(e, e.Lead, pos, buffer, read);
                if (tail != null && pos + read > tailFrom)
                {
                    int from2 = (int)Math.Max(0, tailFrom - pos);
                    Buffer.BlockCopy(buffer, from2, tail, (int)(pos + from2 - tailFrom), read - from2);
                }

                if (pos + read > send)
                {
                    int first = (int)Math.Max(0, send - pos);
                    await body.WriteAsync(buffer.AsMemory(first, read - first), ct).ConfigureAwait(false);
                }

                pos += read;
            }

            await body.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (!ReferenceEquals(source, up))
            {
                source.Dispose();
            }

            // How fast the debrid server delivers: the start of every play, seek and track change waits on it.
            double seconds = up.Clock.Elapsed.TotalSeconds - up.Waited;
            double mb = (pos - from) / 1048576.0;
            if (mb >= 1 || up.Waited >= 1)
            {
                _log.LogInformation(
                    "AIO Stream: source of {File} answered in {Waited:0.0} s, then sent {MB:0.0} MB in {Seconds:0.0} s ({Mbps:0} Mbps) from {Offset:0} MB",
                    up.Name,
                    up.Waited,
                    mb,
                    seconds,
                    seconds > 0 ? mb * 8.388608 / seconds : 0,
                    from / 1048576.0);
            }

            if (tail != null && pos > last)
            {
                lock (e.Gate)
                {
                    if (e.Tail == null || tailFrom < e.TailStart)
                    {
                        e.TailStart = tailFrom;
                        e.Tail = tail;
                    }
                }
            }
        }
    }

    /// <summary>Appends bytes to a cached region when they continue it.</summary>
    private static void Keep(Entry e, Region? region, long pos, byte[] buffer, int count)
    {
        if (region == null || pos > region.End || pos + count <= region.End || Volatile.Read(ref region.Length) >= region.Max)
        {
            return;
        }

        lock (e.Gate)
        {
            long have = region.Length;
            long end = region.Start + have;
            if (pos > end || pos + count <= end)
            {
                return;
            }

            int offset = (int)(end - pos);
            int n = (int)Math.Min(count - offset, region.Max - have);
            while (n > 0)
            {
                int index = (int)(have / Chunk);
                if (index == region.Chunks.Count)
                {
                    region.Chunks.Add(new byte[Chunk]);
                }

                int at = (int)(have % Chunk);
                int part = Math.Min(n, Chunk - at);
                Buffer.BlockCopy(buffer, offset, region.Chunks[index], at, part);
                offset += part;
                have += part;
                n -= part;
            }

            Volatile.Write(ref region.Length, have);
        }
    }

    private Entry EntryFor(StreamTicket ticket)
    {
        Entry e = _entries.GetOrAdd(ticket.Id, _ => new Entry());
        e.Used = DateTime.UtcNow;
        if (_entries.Count > MaxEntries)
        {
            // ToArray is a consistent snapshot: LINQ straight over the dictionary throws while other requests add and
            // remove entries. Entries read in the last moments are in use (a playing stream touches its own as it
            // reads) and stay: dropping one only makes its next request start from nothing.
            lock (_evictLock)
            {
                var all = _entries.ToArray();
                DateTime busy = DateTime.UtcNow - EvictAfterIdle;
                foreach (var old in all
                    .Where(kv => !ReferenceEquals(kv.Value, e) && kv.Value.Used < busy)
                    .OrderBy(kv => kv.Value.Used)
                    .Take(all.Length - MaxEntries))
                {
                    _entries.TryRemove(old); // only if it's still that entry
                }
            }
        }

        return e;
    }

    // ------------------------------------------------------------------ loopback server for ffmpeg

    private void EnsureListening()
    {
        if (_listener != null)
        {
            return;
        }

        lock (_startLock)
        {
            if (_listener != null)
            {
                return;
            }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(64);
            _port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _listener = listener;
            _ = AcceptLoopAsync(listener);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                if (_stop.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            try
            {
                string? head = await ReadRequestAsync(stream, cts.Token).ConfigureAwait(false);
                if (head == null)
                {
                    return;
                }

                string[] lines = head.Split("\r\n");
                string[] first = lines[0].Split(' ');
                string[] path = first.Length >= 2 ? first[1].Split('/', StringSplitOptions.RemoveEmptyEntries) : [];
                StreamTicket? ticket = path.Length == 2 && path[0] == _secret ? _tickets.Get(path[1]) : null;
                bool headOnly = first[0] == "HEAD";
                if (ticket == null || ticket.IsSubtitle || (first[0] != "GET" && !headOnly))
                {
                    await WriteStatusAsync(stream, 404, cts.Token).ConfigureAwait(false);
                    return;
                }

                long start = 0;
                long? end = null;
                bool ranged = false;
                foreach (string line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':', StringComparison.Ordinal);
                    if (colon > 0 && line[..colon].Trim().Equals("Range", StringComparison.OrdinalIgnoreCase))
                    {
                        Match m = RangeHeader.Match(line[(colon + 1)..]);
                        if (m.Success && m.Groups[1].Length > 0)
                        {
                            ranged = true;
                            start = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                            if (m.Groups[2].Length > 0)
                            {
                                end = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                            }
                        }
                    }
                }

                // ffmpeg never needs the fonts attached to an MKV (it repackages video and audio and reads
                // subtitles as text), so they're hidden from it rather than downloaded on every open.
                Entry entry = EntryFor(ticket);
                var body = new AttachmentHider(stream, entry, headOnly ? -1 : start);
                long promised = -1; // one past the last byte promised, once the status line and headers are out
                int status = await SendAsync(
                    ticket,
                    start,
                    end,
                    headOnly,
                    async (size, from, last, type) =>
                    {
                        promised = last + 1;
                        var sb = new StringBuilder();
                        sb.Append(ranged ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                        sb.Append("Content-Type: ").Append(type ?? "application/octet-stream").Append("\r\n");
                        sb.Append("Accept-Ranges: bytes\r\n");
                        sb.Append("Content-Length: ").Append((last - from + 1).ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                        if (ranged)
                        {
                            sb.Append("Content-Range: bytes ").Append(from.ToString(CultureInfo.InvariantCulture)).Append('-')
                                .Append(last.ToString(CultureInfo.InvariantCulture)).Append('/').Append(size.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                        }

                        sb.Append("Connection: close\r\n\r\n");
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), cts.Token).ConfigureAwait(false);
                    },
                    body,
                    cts.Token).ConfigureAwait(false);
                await body.CompleteAsync(cts.Token).ConfigureAwait(false);
                if (promised < 0)
                {
                    if (status != 0)
                    {
                        await WriteStatusAsync(stream, status, cts.Token).ConfigureAwait(false);
                    }
                }
                else if (!headOnly && body.Position < promised)
                {
                    // The source couldn't be read past this point. A status line now would land in the middle of the
                    // file, so the connection just closes: ffmpeg reports that as the stream ending early.
                    _log.LogWarning(
                        "AIO Stream: ffmpeg's read of {File} from byte {Start} ended at byte {At} of {End}: {Reason}",
                        ticket.Filename ?? "stream",
                        start,
                        body.Position,
                        promised,
                        entry.Error ?? "the source stopped sending");
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // ffmpeg seeked (closing this connection) or stopped.
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "AIO Stream: local stream request failed");
            }
        }
    }

    private static async Task<string?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        byte[] buffer = new byte[16 * 1024];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token).ConfigureAwait(false);
            if (read <= 0)
            {
                return null;
            }

            length += read;
            string text = Encoding.ASCII.GetString(buffer, 0, length);
            int endOfHeaders = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (endOfHeaders >= 0)
            {
                return text[..endOfHeaders];
            }
        }

        return null;
    }

    private static Task WriteStatusAsync(NetworkStream stream, int status, CancellationToken ct)
    {
        string reason = status switch { 404 => "Not Found", 416 => "Range Not Satisfiable", _ => "Bad Gateway" };
        return stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), ct).AsTask();
    }

    private sealed class Entry
    {
        public readonly object Gate = new();
        public readonly Region Head = new(0, HeadMax);
        public long Size = -1;
        public long TailStart;
        public byte[]? Tail;

        /// <summary>A request for the end of the file in progress (completes when it ends); null if none.</summary>
        public Task? TailLoading;
        public volatile string? ContentType;
        public volatile string? Error;
        public DateTime Used = DateTime.UtcNow;

        /// <summary>Where the MKV's attachments are and what ffmpeg is shown there instead; null until known.</summary>
        public volatile Layout? Layout;

        /// <summary>The start of the video after hidden attachments, where ffmpeg goes once it has skipped them.</summary>
        public volatile Region? Lead;
    }

    /// <summary>A run of the file kept in memory, from <see cref="Start"/>, in chunks.</summary>
    private sealed class Region
    {
        public readonly List<byte[]> Chunks = new();
        public long Length;

        public Region(long start, int max)
        {
            Start = start;
            Max = max;
        }

        public long Start { get; }

        public int Max { get; }

        public long End => Start + Volatile.Read(ref Length);
    }

    /// <summary>
    /// Bytes <see cref="Patch"/> replace the file's bytes at <see cref="At"/>, hiding everything up to
    /// <see cref="End"/> (no patch: nothing to hide).
    /// </summary>
    private sealed record Layout(long At, byte[]? Patch, long End);

    /// <summary>
    /// Shows ffmpeg an MKV's attachments element (fonts, often tens of MB in releases with many subtitle
    /// tracks) as EBML Void elements of the same length, so it skips them with one seek instead of
    /// downloading them. Only the element's header bytes change; every offset stays the same.
    /// </summary>
    private sealed class AttachmentHider : Stream
    {
        private const uint EbmlId = 0x1A45DFA3, SegmentId = 0x18538067, ClusterId = 0x1F43B675, AttachmentsId = 0x1941A469;
        private const int MinHidden = 1024 * 1024;
        private const int MaxHeld = 8 * 1024 * 1024;
        private static readonly Layout Nothing = new(0, null, 0);

        private readonly Stream _inner;
        private readonly Entry _entry;
        private long _pos;

        // Finding the attachments (a request from byte 0 while the layout isn't known): output is held back
        // until they (or the first cluster) are reached, so their header can still be changed.
        private MemoryStream? _held;
        private long _next;
        private bool _inSegment;

        public AttachmentHider(Stream inner, Entry entry, long start)
        {
            _inner = inner;
            _entry = entry;
            _pos = start;
            if (start == 0 && entry.Layout == null)
            {
                _held = new MemoryStream();
            }
        }

        /// <summary>The end of the hidden attachments when <paramref name="position"/> is inside them, else -1.</summary>
        public long HiddenEnd(long position)
            => _entry.Layout is { Patch: not null } layout && position >= layout.At + layout.Patch.Length && position < layout.End ? layout.End : -1;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _pos;
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            long from = _pos;
            _pos += data.Length;
            if (_held != null)
            {
                _held.Write(data.Span);
                Layout? found = Scan();
                if (found == null && _held.Length < MaxHeld)
                {
                    return;
                }

                _entry.Layout ??= found ?? Nothing;
                if (_entry.Layout.Patch != null)
                {
                    _entry.Lead ??= new Region(_entry.Layout.End, LeadMax);
                }

                await ReleaseAsync(found ?? Nothing, cancellationToken).ConfigureAwait(false);
                return;
            }

            Layout? layout = _entry.Layout;
            if (layout?.Patch != null && from < layout.At + layout.Patch.Length && layout.At < _pos)
            {
                byte[] copy = data.ToArray(); // never change the caller's buffer (it may be the cache)
                Apply(copy, from, layout);
                await _inner.WriteAsync(copy, cancellationToken).ConfigureAwait(false);
                return;
            }

            await _inner.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        /// <summary>Held output stays held until the layout is decided or the response ends.</summary>
        public override Task FlushAsync(CancellationToken cancellationToken)
            => _held == null ? _inner.FlushAsync(cancellationToken) : Task.CompletedTask;

        public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();

        /// <summary>The response is complete: sends anything still held, unchanged.</summary>
        public async Task CompleteAsync(CancellationToken ct)
        {
            if (_held != null)
            {
                await ReleaseAsync(Nothing, ct).ConfigureAwait(false);
            }

            await _inner.FlushAsync(ct).ConfigureAwait(false);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        private async Task ReleaseAsync(Layout layout, CancellationToken ct)
        {
            byte[] all = _held!.ToArray();
            _held = null;
            Apply(all, 0, layout);
            await _inner.WriteAsync(all, ct).ConfigureAwait(false);
            await _inner.FlushAsync(ct).ConfigureAwait(false);
        }

        private static void Apply(byte[] bytes, long bytesAt, Layout layout)
        {
            if (layout.Patch == null)
            {
                return;
            }

            for (int i = 0; i < layout.Patch.Length; i++)
            {
                long at = layout.At + i - bytesAt;
                if (at >= 0 && at < bytes.Length)
                {
                    bytes[at] = layout.Patch[i];
                }
            }
        }

        /// <summary>Walks the top-level elements held so far: the layout once it's decided, else null.</summary>
        private Layout? Scan()
        {
            byte[] buf = _held!.GetBuffer();
            int length = (int)_held.Length;
            while (true)
            {
                int read = ReadHeader(buf, length, _next, out uint id, out int headerLength, out long size);
                if (read == 0)
                {
                    return null; // wait for more bytes
                }

                if (read < 0 || (_next == 0 && id != EbmlId))
                {
                    return Nothing; // not Matroska, or not as expected
                }

                long dataStart = _next + headerLength;
                if (!_inSegment && id == SegmentId)
                {
                    _inSegment = true;
                    _next = dataStart;
                    continue;
                }

                if (size < 0 || (_inSegment && id == ClusterId))
                {
                    return Nothing; // attachments after the video, if any: ffmpeg only goes there when asked
                }

                if (_inSegment && id == AttachmentsId)
                {
                    return size >= MinHidden && VoidHeader(headerLength, size) is byte[] patch ? new Layout(_next, patch, dataStart + size) : Nothing;
                }

                _next = dataStart + size;
            }
        }

        /// <summary>
        /// Header bytes (as many as the original header) that turn the element into Void elements covering
        /// exactly the same bytes: one Void if its size field fits, else a small Void in front of it.
        /// </summary>
        private static byte[]? VoidHeader(int header, long payload)
        {
            for (int sizeLength = 8; sizeLength >= 1; sizeLength--)
            {
                int lead = header - 1 - sizeLength;
                if (lead < 0 || lead == 1 || lead > 128 || payload >= (1L << (7 * sizeLength)) - 1)
                {
                    continue;
                }

                var patch = new byte[header];
                if (lead >= 2)
                {
                    patch[0] = 0xEC;
                    patch[1] = (byte)(0x80 | (lead - 2)); // followed by lead - 2 zero bytes
                }

                patch[lead] = 0xEC;
                for (int b = 0; b < sizeLength; b++)
                {
                    patch[lead + 1 + b] = (byte)(payload >> (8 * (sizeLength - 1 - b)));
                }

                patch[lead + 1] |= (byte)(0x80 >> (sizeLength - 1));
                return patch;
            }

            return null;
        }

        /// <summary>An element's ID and size at <paramref name="at"/>: 1 when read, 0 when more bytes are needed, -1 when invalid.</summary>
        private static int ReadHeader(byte[] buf, int length, long at, out uint id, out int headerLength, out long size)
        {
            id = 0;
            headerLength = 0;
            size = 0;
            if (at >= length)
            {
                return 0;
            }

            int idLength = buf[at] >= 0x80 ? 1 : buf[at] >= 0x40 ? 2 : buf[at] >= 0x20 ? 3 : buf[at] >= 0x10 ? 4 : 0;
            if (idLength == 0)
            {
                return -1;
            }

            if (at + idLength >= length)
            {
                return 0;
            }

            for (int i = 0; i < idLength; i++)
            {
                id = (id << 8) | buf[at + i];
            }

            long s = at + idLength;
            byte first = buf[s];
            int n = 1;
            while (n <= 8 && (first & (0x80 >> (n - 1))) == 0)
            {
                n++;
            }

            if (n > 8)
            {
                return -1;
            }

            if (s + n > length)
            {
                return 0;
            }

            long value = first & (0xFF >> n);
            bool unknown = value == (0xFF >> n);
            for (int i = 1; i < n; i++)
            {
                value = (value << 8) | buf[s + i];
                unknown &= buf[s + i] == 0xFF;
            }

            headerLength = idLength + n;
            size = unknown ? -1 : value;
            return 1;
        }
    }

    private sealed class Upstream : IDisposable
    {
        public Upstream(HttpRequestMessage request, HttpResponseMessage response, Stream stream, long skip, string name, System.Diagnostics.Stopwatch clock)
        {
            Name = name;
            Clock = clock;
            Waited = clock.Elapsed.TotalSeconds;
            Request = request;
            Response = response;
            Stream = stream;
            Skip = skip;
        }

        public HttpRequestMessage Request { get; }

        public HttpResponseMessage Response { get; }

        public Stream Stream { get; }

        public long Skip { get; }

        public string Name { get; }

        /// <summary>Started when the request was sent.</summary>
        public System.Diagnostics.Stopwatch Clock { get; }

        /// <summary>Seconds until the source answered (redirects included).</summary>
        public double Waited { get; }

        public void Dispose()
        {
            Stream.Dispose();
            Response.Dispose();
            Request.Dispose();
        }
    }
}
