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
    private const int TailMax = 4 * 1024 * 1024;
    private const int Chunk = 1024 * 1024;
    private const int MaxEntries = 4;
    private const int Prefetch = 2 * 1024 * 1024;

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
    public async Task<int> SendAsync(StreamTicket ticket, long start, long? end, bool headOnly, HeaderWriter headers, Stream body, CancellationToken ct)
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

            long headLength = Volatile.Read(ref e.HeadLength);
            if (last < headLength || (tail != null && start >= tailStart))
            {
                await headers(size, start, last, e.ContentType).ConfigureAwait(false);
                if (!headOnly)
                {
                    await SendCachedAsync(e, tail, tailStart, start, last, body, ct).ConfigureAwait(false);
                }

                return 0;
            }

            if (headOnly)
            {
                await headers(size, start, last, e.ContentType).ConfigureAwait(false);
                return 0;
            }

            if (start < headLength)
            {
                // The part we have goes first. The rest is requested only once the reader gets near its end:
                // readers that wanted just the header (and then jump to the index) cost no request.
                Task<Upstream?>? rest = null;
                try
                {
                    await headers(size, start, last, e.ContentType).ConfigureAwait(false);
                    for (long pos = start; pos < headLength;)
                    {
                        if (rest == null && headLength - pos <= Prefetch)
                        {
                            rest = OpenAsync(ticket, e, headLength, last, ct);
                        }

                        long to = Math.Min(headLength - 1, pos + Chunk - 1);
                        await SendCachedAsync(e, null, 0, pos, to, body, ct).ConfigureAwait(false);
                        pos = to + 1;
                    }

                    rest ??= OpenAsync(ticket, e, headLength, last, ct);
                }
                catch
                {
                    _ = rest?.ContinueWith(t => t.Result?.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                    throw;
                }

                using Upstream? up = await rest.ConfigureAwait(false);
                if (up != null)
                {
                    await RelayAsync(e, up, headLength, headLength, last, body, ct).ConfigureAwait(false);
                }

                return 0;
            }
        }

        // A read near the end (the MKV index) fetches the whole last TailMax, so the next reader of the index,
        // which may start a few bytes earlier, finds it all in the cache.
        long fetchFrom = size >= 0 && end is null && start > size - TailMax ? Math.Max(0, size - TailMax) : start;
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
                await RelayAsync(e, up, fetchFrom, start, last, body, ct).ConfigureAwait(false);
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

    private static async Task SendCachedAsync(Entry e, byte[]? tail, long tailStart, long start, long last, Stream body, CancellationToken ct)
    {
        long pos = start;
        while (pos <= last)
        {
            ReadOnlyMemory<byte> piece;
            if (tail != null && pos >= tailStart)
            {
                piece = tail.AsMemory((int)(pos - tailStart), (int)Math.Min(Chunk, last - pos + 1));
            }
            else
            {
                byte[] chunk;
                lock (e.Gate)
                {
                    chunk = e.Head[(int)(pos / Chunk)];
                }

                int offset = (int)(pos % Chunk);
                piece = chunk.AsMemory(offset, (int)Math.Min(Chunk - offset, last - pos + 1));
            }

            await body.WriteAsync(piece, ct).ConfigureAwait(false);
            pos += piece.Length;
        }

        await body.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Why the source couldn't be read last time, if it couldn't.</summary>
    public string? ErrorFor(StreamTicket ticket) => _entries.TryGetValue(ticket.Id, out Entry? e) ? e.Error : null;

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
            string url = attempt == 0 && ticket.ResolvedUrl != null && DateTime.UtcNow - ticket.ResolvedAt < TimeSpan.FromMinutes(45)
                ? ticket.ResolvedUrl
                : ticket.Url;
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
                return null;
            }

            int status = (int)response.StatusCode;
            if (status >= 300)
            {
                response.Dispose();
                request.Dispose();
                e.Error = $"The stream link answered {status}.";
                if (status == 416)
                {
                    return null;
                }

                continue; // the debrid link may have expired: resolve again once
            }

            ticket.ResolvedUrl = url;
            ticket.ResolvedAt = DateTime.UtcNow;
            e.Error = null;
            var content = response.Content.Headers;
            long size = content.ContentRange?.Length
                        ?? (status == 200 ? content.ContentLength ?? -1 : -1);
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
    private async Task RelayAsync(Entry e, Upstream up, long from, long send, long last, Stream body, CancellationToken ct)
    {
        byte[] buffer = new byte[128 * 1024];
        long size = Volatile.Read(ref e.Size);
        long pos = from;
        long skip = up.Skip;

        // Bytes of the last TailMax that pass through, kept if this request reaches the end of the file.
        long tailFrom = size > 0 ? Math.Max(from, size - TailMax) : long.MaxValue;
        byte[]? tail = last == size - 1 && tailFrom <= last ? new byte[last - tailFrom + 1] : null;
        try
        {
            while (pos <= last)
            {
                int want = (int)Math.Min(buffer.Length, skip > 0 ? skip : last - pos + 1);
                int read = await up.Stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                if (skip > 0)
                {
                    skip -= read;
                    continue;
                }

                Keep(e, pos, buffer, read);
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

    /// <summary>Appends bytes to the cached start of the file when they continue it.</summary>
    private static void Keep(Entry e, long pos, byte[] buffer, int count)
    {
        if (pos >= HeadMax || pos > Volatile.Read(ref e.HeadLength))
        {
            return;
        }

        lock (e.Gate)
        {
            long have = e.HeadLength;
            if (pos > have || pos + count <= have)
            {
                return;
            }

            int offset = (int)(have - pos);
            int n = (int)Math.Min(count - offset, HeadMax - have);
            while (n > 0)
            {
                int index = (int)(have / Chunk);
                if (index == e.Head.Count)
                {
                    e.Head.Add(new byte[Chunk]);
                }

                int at = (int)(have % Chunk);
                int part = Math.Min(n, Chunk - at);
                Buffer.BlockCopy(buffer, offset, e.Head[index], at, part);
                offset += part;
                have += part;
                n -= part;
            }

            Volatile.Write(ref e.HeadLength, have);
        }
    }

    private Entry EntryFor(StreamTicket ticket)
    {
        Entry e = _entries.GetOrAdd(ticket.Id, _ => new Entry());
        e.Used = DateTime.UtcNow;
        if (_entries.Count > MaxEntries)
        {
            foreach (var old in _entries.OrderBy(kv => kv.Value.Used).Take(_entries.Count - MaxEntries).ToList())
            {
                _entries.TryRemove(old.Key, out _);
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

                int status = await SendAsync(
                    ticket,
                    start,
                    end,
                    headOnly,
                    async (size, from, last, type) =>
                    {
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
                    stream,
                    cts.Token).ConfigureAwait(false);
                if (status != 0)
                {
                    await WriteStatusAsync(stream, status, cts.Token).ConfigureAwait(false);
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
        public readonly List<byte[]> Head = new();
        public long Size = -1;
        public long HeadLength;
        public long TailStart;
        public byte[]? Tail;
        public volatile string? ContentType;
        public volatile string? Error;
        public DateTime Used = DateTime.UtcNow;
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
