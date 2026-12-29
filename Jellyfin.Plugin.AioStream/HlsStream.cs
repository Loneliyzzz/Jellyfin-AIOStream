using System.Globalization;
using System.Numerics;
using System.Text;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// A repackaged (or converted) stream as HLS, for Apple's players: Safari, every browser on iOS and the Jellyfin
/// iOS app play MP4 only when they can ask for byte ranges, which a stream ffmpeg is still writing can't offer.
/// ffmpeg writes MPEG-TS to a pipe (H.264: the format Apple's players handle best), or fragmented MP4 with a new
/// fragment at a video keyframe every few seconds (HEVC, which they take only in MP4), and this cuts it into segments at video
/// keyframes, listed in a playlist that grows as they are made. The pipe is read only while the stream is less than <see cref="Lookahead"/> seconds ahead of the
/// segment the player asked for last: like a browser that stops reading, that makes ffmpeg wait for the viewer
/// instead of downloading the whole file to disk.
/// </summary>
public sealed class HlsStream : IDisposable
{
    /// <summary>The first segment is short so playback starts soon; later ones are a few seconds each.</summary>
    private const double FirstSegmentSeconds = 2;

    private const double SegmentSeconds = 6;

    /// <summary>A fragment that would make a segment longer than this starts the next one (one fragment can still be longer).</summary>
    private const double MaxSegmentSeconds = 10;

    /// <summary>
    /// The playlist's target duration, at least: players take it to be fixed, so it should never have to grow. 12 s
    /// covers x264's default keyframe interval (250 frames, 10.4 s at 23.976 fps), the longest fragment copied video has.
    /// </summary>
    private const int MinTargetDuration = 12;

    /// <summary>How far ahead of the player the stream is made, in seconds.</summary>
    private const double Lookahead = 120;

    /// <summary>The same until a player has asked for anything: enough to start with, of a stream that may not be watched after all.</summary>
    private const double Unwatched = 30;

    /// <summary>
    /// Past <see cref="Lookahead"/> a segment is still added this often. A playlist without an end has to keep growing:
    /// Apple's players take one that stays the same for 1.5 target durations (18 s) as broken, and never ask for another
    /// segment. On mobile data they fill their buffer in one go and then ask for nothing for a minute or more, which
    /// used to stop the playlist, and with it the video once the buffer ran out.
    /// </summary>
    private static readonly TimeSpan KeepGrowing = TimeSpan.FromSeconds(MinTargetDuration * 0.75);

    /// <summary>
    /// No further ahead than this, in seconds, however long the player is quiet: only a paused one is for this long
    /// (about five minutes), and the page starts a new stream if that one can't go on.
    /// </summary>
    private const double MaxLookahead = 360;

    /// <summary>
    /// Segments further behind the player than this are deleted, which keeps a 4K stream's temporary files to a few
    /// GB. The page only seeks within what the player has buffered; further back restarts ffmpeg, as any far seek does.
    /// </summary>
    private const double KeepBehind = 180;

    /// <summary>
    /// Segments listed before the playlist is handed out. A playlist without an end is a live one to players, and
    /// they won't start one too close to its end: Apple's rule is three target durations; Chrome fails on one segment.
    /// Two are enough once they last longer than the target duration (<see cref="ReadySeconds"/>): players reload the
    /// playlist once per target duration, and by then it lists more.
    /// </summary>
    private const int ReadyAfter = 3;

    /// <summary>How much video two segments must hold to be handed out without waiting for a third.</summary>
    private const double ReadySeconds = MinTargetDuration + 1;

    private readonly object _lock = new();
    private readonly List<Segment> _segments = new();
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[]? _init;
    private string? _codecs;
    private string? _resolution;
    private readonly string? _videoRange;
    private readonly double _frameRate;
    private long _masterAt = -1;
    private bool _ended;
    private int _requested = -1;
    private int _playlistRequests;
    private int _initRequests;
    private int _segmentRequests;
    private int _lastSegment = -1;
    private int _repeats;
    private int _sending;
    private long _publishedAt = Environment.TickCount64;
    private long _lastAccess = Environment.TickCount64;

    /// <param name="frameRate">Frames per second, 0 when unknown.</param>
    public HlsStream(string folder, bool ts, string? videoRange = null, double frameRate = 0)
    {
        _frameRate = frameRate;
        _videoRange = videoRange;
        Folder = folder;
        Ts = ts;
    }

    /// <summary>MPEG-TS segments; otherwise fragmented MP4 ones, with an init segment.</summary>
    public bool Ts { get; }

    /// <summary>The segments' file extension.</summary>
    public string Extension => Ts ? ".ts" : ".m4s";

    /// <summary>Where the segments are written.</summary>
    public string Folder { get; }

    /// <summary>True once the playlist can be played (<see cref="ReadyAfter"/> segments, two long ones, or all of a short file); false if it never will be.</summary>
    public Task<bool> Ready => _ready.Task;

    /// <summary>How many segments have been made.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _segments.Count;
            }
        }
    }

    /// <summary>How long since the player last asked for the playlist or a segment.</summary>
    public TimeSpan Idle => TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastAccess));

    /// <summary>The init segment (ftyp + moov), once ffmpeg has written it.</summary>
    public byte[]? Init
    {
        get
        {
            Touch();
            lock (_lock)
            {
                _initRequests++;
                return _init;
            }
        }
    }

    /// <summary>How many times the playlist has been asked for.</summary>
    public int PlaylistRequests
    {
        get
        {
            lock (_lock)
            {
                return _playlistRequests;
            }
        }
    }

    /// <summary>How many times the init segment has been asked for.</summary>
    public int InitRequests
    {
        get
        {
            lock (_lock)
            {
                return _initRequests;
            }
        }
    }

    /// <summary>How many times a segment has been asked for.</summary>
    public int SegmentRequests
    {
        get
        {
            lock (_lock)
            {
                return _segmentRequests;
            }
        }
    }

    /// <summary>How many times in a row the player has asked for the same segment (it can't use it when that keeps growing).</summary>
    public int Repeats
    {
        get
        {
            lock (_lock)
            {
                return _repeats;
            }
        }
    }

    /// <summary>Whether a segment is on its way to the player: on a slow connection one takes longer than it plays.</summary>
    public bool Sending => Volatile.Read(ref _sending) > 0;

    /// <summary>Called as each segment is made.</summary>
    public Action? Made { get; set; }

    /// <summary>Whether there are segments the player hasn't asked for.</summary>
    public bool More => Count > 0 && !PlayerReachedEnd;

    /// <summary>A segment starts being sent; <see cref="EndSend"/> follows once it's out, or the player has gone.</summary>
    public void BeginSend() => Interlocked.Increment(ref _sending);

    public void EndSend() => Interlocked.Decrement(ref _sending);

    /// <summary>The RFC 6381 codecs of an MP4 stream (as in "hvc1.2.4.L120.90,mp4a.40.2"), once its init segment is in.</summary>
    public string? Codecs
    {
        get
        {
            lock (_lock)
            {
                return _codecs;
            }
        }
    }

    /// <summary>
    /// A multivariant playlist with the one stream, declaring its codecs, bitrate and size, as Jellyfin's own HLS
    /// starts: without one, Apple's players guess, and may not take HEVC in MP4. Null when the codecs aren't known.
    /// </summary>
    public string? MasterPlaylist()
    {
        Touch();
        lock (_lock)
        {
            if (_codecs == null || _segments.Count == 0)
            {
                return null;
            }

            double peak = 0, bits = 0, seconds = 0;
            foreach (Segment seg in _segments.Where(x => x.Duration > 0.5))
            {
                peak = Math.Max(peak, seg.Bytes * 8 / seg.Duration);
                bits += seg.Bytes * 8;
                seconds += seg.Duration;
            }

            long average = seconds > 0 ? (long)(bits / seconds) : 0;
            long bandwidth = Math.Max((long)(peak * 1.2), average + 1);
            var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-INDEPENDENT-SEGMENTS\n#EXT-X-STREAM-INF:BANDWIDTH=");
            sb.Append(bandwidth.ToString(CultureInfo.InvariantCulture))
                .Append(",AVERAGE-BANDWIDTH=").Append(average.ToString(CultureInfo.InvariantCulture))
                .Append(",CODECS=\"").Append(_codecs).Append('"');
            if (_videoRange is "PQ" or "HLG")
            {
                sb.Append(",VIDEO-RANGE=").Append(_videoRange);
            }

            if (_resolution != null)
            {
                sb.Append(",RESOLUTION=").Append(_resolution);
            }

            if (_frameRate > 0)
            {
                // Apple asks for it, and its players turn HDR down without it.
                sb.Append(",FRAME-RATE=").Append(_frameRate.ToString("0.000", CultureInfo.InvariantCulture));
            }

            return sb.Append("\nindex.m3u8\n").ToString();
        }
    }

    /// <summary>The player asked for the multivariant playlist.</summary>
    public void MasterAsked() => Volatile.Write(ref _masterAt, Environment.TickCount64);

    /// <summary>
    /// Seconds since the player last asked for the multivariant playlist, -1 if it hasn't. One that likes it asks for the
    /// playlist it names right after; one that doesn't asks for nothing more, and says nothing about it.
    /// </summary>
    public double SinceMaster => Volatile.Read(ref _masterAt) is >= 0 and long at ? (Environment.TickCount64 - at) / 1000.0 : -1;

    /// <summary>What the player has asked for so far, for the log.</summary>
    public string Requests
    {
        get
        {
            lock (_lock)
            {
                return _playlistRequests == 0
                    ? "the player never asked for the playlist"
                    : string.Format(
                        CultureInfo.InvariantCulture,
                        "the player asked for the playlist {0} times, the init segment {1} times and segments {2} times (up to #{3})",
                        _playlistRequests,
                        _initRequests,
                        _segmentRequests,
                        _requested);
            }
        }
    }

    /// <summary>
    /// The media playlist. EVENT: segments are only added, and #EXT-X-ENDLIST follows once ffmpeg has finished.
    /// EXT-X-START makes players begin at the start, not at the newest segment as they would for a live stream.
    /// </summary>
    public string Playlist()
    {
        Touch();
        var sb = new StringBuilder(4096);
        lock (_lock)
        {
            _playlistRequests++;
            double longest = _segments.Count == 0 ? 0 : _segments.Max(s => s.Duration);
            sb.Append("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:")
                .Append(Math.Max(MinTargetDuration, (int)Math.Round(longest, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture))
                .Append("\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:EVENT\n#EXT-X-START:TIME-OFFSET=0,PRECISE=YES\n")
                .Append(Ts ? "#EXT-X-INDEPENDENT-SEGMENTS\n" : "#EXT-X-INDEPENDENT-SEGMENTS\n#EXT-X-MAP:URI=\"init.mp4\"\n");
            foreach (Segment s in _segments)
            {
                sb.Append("#EXTINF:").Append(s.Duration.ToString("0.000", CultureInfo.InvariantCulture)).Append(",\n")
                    .Append(s.Index.ToString(CultureInfo.InvariantCulture)).Append(Extension).Append('\n');
            }

            if (_ended)
            {
                sb.Append("#EXT-X-ENDLIST\n");
            }
        }

        return sb.ToString();
    }

    /// <summary>The file of segment <paramref name="index"/>, or null when it isn't there (not made yet, or deleted).</summary>
    public string? SegmentPath(int index)
    {
        Touch();
        lock (_lock)
        {
            _segmentRequests++;
            _repeats = index == _lastSegment ? _repeats + 1 : 1;
            _lastSegment = index;
            if (index < 0 || index >= _segments.Count || _segments[index].Deleted)
            {
                return null;
            }

            if (index > _requested)
            {
                _requested = index;
                Trim();
            }

            return PathOf(index);
        }
    }

    /// <summary>
    /// Reads ffmpeg's output until it ends and returns how many segments it made (<paramref name="ready"/> is called
    /// once there are enough to play). Throws <see cref="OperationCanceledException"/> once the player has asked for
    /// nothing for <paramref name="idleLimit"/>.
    /// </summary>
    public Task<int> SegmentAsync(Stream input, TimeSpan idleLimit, Action? ready, CancellationToken ct) =>
        Ts ? SegmentTsAsync(input, idleLimit, ready, ct) : SegmentMp4Async(input, idleLimit, ready, ct);

    /// <summary>
    /// Cuts MPEG-TS at video keyframes (packets that start a PES with the random access flag, as ffmpeg marks
    /// them). Each segment starts with the stream's PAT and PMT, so it can be played on its own.
    /// </summary>
    private async Task<int> SegmentTsAsync(Stream input, TimeSpan idleLimit, Action? ready, CancellationToken ct)
    {
        const int Packet = 188;
        Directory.CreateDirectory(Folder);
        byte[] buffer = new byte[Packet * 512];
        byte[]? pat = null, pmt = null;
        int filled = 0, pmtPid = -1, videoPid = -1, index = 0, made = 0;
        long segmentPts = -1, highestPts = -1, previousPts = -1, wrap = 0;
        double start = 0; // where the segment being written starts in the playlist
        FileStream? file = null;
        try
        {
            await WaitForPlayerAsync(0, idleLimit, ct).ConfigureAwait(false);
            while (true)
            {
                int read = await input.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                filled += read;
                int run = 0, p = 0; // packets from run to p go to the segment being written
                for (; p + Packet <= filled; p += Packet)
                {
                    if (buffer[p] != 0x47)
                    {
                        throw new InvalidDataException("ffmpeg's MPEG-TS lost packet sync.");
                    }

                    int pid = (buffer[p + 1] & 0x1F) << 8 | buffer[p + 2];
                    bool unitStart = (buffer[p + 1] & 0x40) != 0;
                    int control = buffer[p + 3] >> 4 & 3;
                    bool randomAccess = false;
                    int payload = p + 4;
                    if ((control & 2) != 0)
                    {
                        int adaptation = buffer[p + 4];
                        randomAccess = adaptation > 0 && (buffer[p + 5] & 0x40) != 0;
                        payload = p + 5 + adaptation;
                    }

                    if ((control & 1) == 0 || payload >= p + Packet)
                    {
                        continue;
                    }

                    if (pid == 0 && unitStart)
                    {
                        pat = buffer[p..(p + Packet)];
                        pmtPid = Ts188.PmtPid(buffer, payload, p + Packet);
                    }
                    else if (pid == pmtPid && unitStart)
                    {
                        pmt = buffer[p..(p + Packet)];
                        videoPid = Ts188.VideoPid(buffer, payload, p + Packet);
                    }
                    else if (pid == videoPid && unitStart && Ts188.Pts(buffer, payload, p + Packet) is long raw)
                    {
                        // 33-bit timestamps wrap every 26.5 hours: count on from before.
                        if (previousPts >= 0 && raw < previousPts - (1L << 32))
                        {
                            wrap += 1L << 33;
                        }

                        previousPts = raw;
                        long pts = raw + wrap;
                        highestPts = Math.Max(highestPts, pts);
                        if (!randomAccess)
                        {
                            continue;
                        }

                        if (segmentPts < 0)
                        {
                            segmentPts = pts;
                            continue;
                        }

                        double length = (pts - segmentPts) / 90000.0;
                        if (length < (index == 0 ? FirstSegmentSeconds : SegmentSeconds))
                        {
                            continue;
                        }

                        // A keyframe far enough on: the segment ends before it, and the next starts with it.
                        file ??= Create(index);
                        await file.WriteAsync(buffer.AsMemory(run, p - run), ct).ConfigureAwait(false);
                        run = p;
                        await EndSegmentAsync(length).ConfigureAwait(false);
                        segmentPts = pts;
                        await WaitForPlayerAsync(start, idleLimit, ct).ConfigureAwait(false);
                        file = Create(index);
                        if (pat != null && pmt != null)
                        {
                            await file.WriteAsync(pat, ct).ConfigureAwait(false);
                            await file.WriteAsync(pmt, ct).ConfigureAwait(false);
                        }
                    }
                }

                if (p > run)
                {
                    file ??= Create(index);
                    await file.WriteAsync(buffer.AsMemory(run, p - run), ct).ConfigureAwait(false);
                }

                // A part packet waits for the rest.
                Buffer.BlockCopy(buffer, p, buffer, 0, filled - p);
                filled -= p;
            }

            // The last segment runs to its last frame (and about one frame's length after).
            if (file != null && segmentPts >= 0 && highestPts > segmentPts)
            {
                await EndSegmentAsync((highestPts - segmentPts) / 90000.0 + 0.04).ConfigureAwait(false);
            }
        }
        finally
        {
            if (file != null)
            {
                await file.DisposeAsync().ConfigureAwait(false);
            }
        }

        return made;

        async Task EndSegmentAsync(double length)
        {
            await file!.DisposeAsync().ConfigureAwait(false);
            file = null;
            made++;
            if (Publish(index, start, length))
            {
                ready?.Invoke();
            }

            index++;
            start += length;
        }
    }

    /// <summary>The styp box ffmpeg's HLS muxer starts its MP4 segments with (brand msdh, compatible msdh and msix).</summary>
    private static readonly byte[] SegmentType =
    [
        0, 0, 0, 24, (byte)'s', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'s', (byte)'d', (byte)'h',
        0, 0, 0, 0, (byte)'m', (byte)'s', (byte)'d', (byte)'h', (byte)'m', (byte)'s', (byte)'i', (byte)'x',
    ];

    private FileStream Create(int index) =>
        new(PathOf(index), FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete, 1 << 16);

    /// <summary>
    /// Cuts fragmented MP4 between fragments (sidx + moof + mdat), each of which starts at a video keyframe. Segments
    /// are laid out as ffmpeg's own HLS muxer lays them out (Apple's players are fussy about fragmented MP4): a styp,
    /// then the fragment's sidx boxes, its moof and its mdat.
    /// </summary>
    private async Task<int> SegmentMp4Async(Stream input, TimeSpan idleLimit, Action? ready, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        byte[] head = new byte[16];
        var initParts = new List<byte[]>();
        var indexes = new List<byte[]>(); // the next fragment's sidx boxes
        Mp4.Track? video = null;
        FileStream? file = null;
        int index = 0, made = 0;
        double start = 0, length = 0; // the segment being written: where it starts, how long it is so far
        try
        {
            while (true)
            {
                await WaitForPlayerAsync(start + length, idleLimit, ct).ConfigureAwait(false);
                if (!await FillAsync(input, head, 0, 8, ct).ConfigureAwait(false))
                {
                    break;
                }

                long size = Mp4.U32(head, 0);
                string type = Encoding.ASCII.GetString(head, 4, 4);
                int headLength = 8;
                if (size == 1)
                {
                    if (!await FillAsync(input, head, 8, 8, ct).ConfigureAwait(false))
                    {
                        break;
                    }

                    size = (long)Mp4.U64(head, 8);
                    headLength = 16;
                }

                if (size < headLength)
                {
                    throw new InvalidDataException("ffmpeg wrote an MP4 box of an unexpected size.");
                }

                long body = size - headLength;
                if (type == "mdat")
                {
                    // The fragment's samples, straight to the segment file: a 4K fragment can be 100 MB.
                    if (file == null)
                    {
                        throw new InvalidDataException("ffmpeg wrote media data before a fragment header.");
                    }

                    await file.WriteAsync(head.AsMemory(0, headLength), ct).ConfigureAwait(false);
                    if (!await CopyAsync(input, file, body, ct).ConfigureAwait(false))
                    {
                        break;
                    }

                    // Each fragment starts at a keyframe, so a segment can end after any of them.
                    if (length >= (index == 0 ? FirstSegmentSeconds : SegmentSeconds))
                    {
                        await EndSegmentAsync().ConfigureAwait(false);
                    }

                    continue;
                }

                if (body > 64 << 20)
                {
                    throw new InvalidDataException($"ffmpeg wrote an unexpectedly large '{type}' box.");
                }

                byte[] box = new byte[size];
                Buffer.BlockCopy(head, 0, box, 0, headLength);
                if (!await FillAsync(input, box, headLength, (int)body, ct).ConfigureAwait(false))
                {
                    break;
                }

                switch (type)
                {
                    case "ftyp":
                        initParts.Add(box);
                        break;
                    case "moov":
                        initParts.Add(box);
                        video = Mp4.VideoTrack(box) ?? throw new InvalidDataException("ffmpeg's output has no video track.");
                        lock (_lock)
                        {
                            _init = initParts.SelectMany(b => b).ToArray();
                            (_codecs, _resolution) = Mp4.Codecs(box);
                        }

                        break;
                    case "sidx":
                        indexes.Add(box);
                        break;
                    case "moof":
                        if (video == null)
                        {
                            throw new InvalidDataException("ffmpeg wrote a fragment before the movie header.");
                        }

                        // Its length is in its header, before its samples: one that would make the segment
                        // too long starts the next instead.
                        double seconds = Mp4.VideoSeconds(box, video);
                        if (file != null && length > 0 && length + seconds > MaxSegmentSeconds)
                        {
                            await EndSegmentAsync().ConfigureAwait(false);
                        }

                        if (file == null)
                        {
                            file = Create(index);
                            await file.WriteAsync(SegmentType, ct).ConfigureAwait(false);
                        }

                        foreach (byte[] sidx in indexes)
                        {
                            await file.WriteAsync(sidx, ct).ConfigureAwait(false);
                        }

                        indexes.Clear();
                        await file.WriteAsync(box, ct).ConfigureAwait(false);
                        length += seconds;
                        break;
                    default:
                        // An mfra index at the end and the like: players don't need them.
                        break;
                }
            }

            if (file != null && length > 0)
            {
                await EndSegmentAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (file != null)
            {
                await file.DisposeAsync().ConfigureAwait(false);
            }
        }

        return made;

        // The segment being written is complete: list it and start the next.
        async Task EndSegmentAsync()
        {
            await file!.DisposeAsync().ConfigureAwait(false);
            file = null;
            made++;
            if (Publish(index, start, length))
            {
                ready?.Invoke();
            }

            index++;
            start += length;
            length = 0;
        }
    }

    /// <summary>Forgets an attempt that made no segment, before the next one (without hardware encoding...).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _segments.Clear();
            _init = null;
            _codecs = null;
            _resolution = null;
            _requested = -1;
        }

        try
        {
            if (Directory.Exists(Folder))
            {
                Directory.Delete(Folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Seconds of video in the segments made so far (from the stream's start).</summary>
    public double MadeSeconds
    {
        get
        {
            lock (_lock)
            {
                return _segments.Count == 0 ? 0 : _segments[^1].Start + _segments[^1].Duration;
            }
        }
    }

    /// <summary>The part of the stream there is to jump to, in seconds from its start: the segments made and not deleted yet.</summary>
    public (double From, double Until) Kept
    {
        get
        {
            lock (_lock)
            {
                Segment? first = _segments.Find(s => !s.Deleted);
                return first == null ? (0, 0) : (first.Start, _segments[^1].Start + _segments[^1].Duration);
            }
        }
    }

    /// <summary>Whether the player has asked for the last segment made.</summary>
    public bool PlayerReachedEnd
    {
        get
        {
            lock (_lock)
            {
                return _segments.Count > 0 && Math.Max(_requested, _lastSegment) >= _segments[^1].Index;
            }
        }
    }

    /// <summary>ffmpeg is done: <paramref name="complete"/> when it reached the end of the file (the playlist then ends).</summary>
    public void Finish(bool complete)
    {
        bool any;
        lock (_lock)
        {
            any = _segments.Count > 0;
            _ended = complete && any;
        }

        _ready.TrySetResult(any);
    }

    public void Dispose()
    {
        Finish(false);
        Reset();
    }

    private void Touch() => Interlocked.Exchange(ref _lastAccess, Environment.TickCount64);

    private string PathOf(int index) => Path.Combine(Folder, index.ToString(CultureInfo.InvariantCulture) + Extension);

    /// <summary>Lists a finished segment; true when that makes the stream ready to play.</summary>
    private bool Publish(int index, double start, double length)
    {
        int count;
        double listed = start + length;
        lock (_lock)
        {
            long bytes = 0;
            try
            {
                bytes = new FileInfo(PathOf(index)).Length;
            }
            catch (IOException)
            {
            }

            _segments.Add(new Segment(index, start, length) { Bytes = bytes });
            _publishedAt = Environment.TickCount64;
            count = _segments.Count;
            Trim();
        }

        Made?.Invoke();
        return (count >= ReadyAfter || (count >= 2 && listed >= ReadySeconds)) && _ready.TrySetResult(true);
    }

    /// <summary>Deletes segments long behind the player. Called with the lock held.</summary>
    private void Trim()
    {
        if (_requested < 0 || _requested >= _segments.Count)
        {
            return;
        }

        double keepFrom = _segments[_requested].Start - KeepBehind;
        foreach (Segment s in _segments)
        {
            if (s.Start + s.Duration >= keepFrom)
            {
                break;
            }

            if (!s.Deleted)
            {
                s.Deleted = true;
                try
                {
                    File.Delete(PathOf(s.Index));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    /// <summary>Holds ffmpeg back while the stream is far enough ahead of the player, as far as the playlist allows (see <see cref="KeepGrowing"/>).</summary>
    private async Task WaitForPlayerAsync(double made, TimeSpan idleLimit, CancellationToken ct)
    {
        while (true)
        {
            if (Idle > idleLimit)
            {
                throw new OperationCanceledException("The player stopped asking for the stream.");
            }

            double asked;
            bool due, unwatched;
            lock (_lock)
            {
                due = Environment.TickCount64 - _publishedAt >= KeepGrowing.TotalMilliseconds;
                asked = _requested >= 0 && _requested < _segments.Count ? _segments[_requested].Start : 0;
                unwatched = _ready.Task.IsCompleted && _playlistRequests == 0 && _segmentRequests == 0 && SinceMaster < 0;
            }

            if (made - asked < (unwatched ? Unwatched : due ? MaxLookahead : Lookahead))
            {
                return;
            }

            await Task.Delay(400, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Reads exactly <paramref name="count"/> bytes; false at the end of the stream.</summary>
    private static async Task<bool> FillAsync(Stream input, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        while (count > 0)
        {
            int read = await input.ReadAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
            count -= read;
        }

        return true;
    }

    private static async Task<bool> CopyAsync(Stream input, Stream output, long count, CancellationToken ct)
    {
        byte[] buffer = new byte[81920];
        while (count > 0)
        {
            int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            count -= read;
        }

        return true;
    }

    private sealed class Segment
    {
        public Segment(int index, double start, double duration)
        {
            Index = index;
            Start = start;
            Duration = duration;
        }

        public int Index { get; }

        public double Start { get; }

        public double Duration { get; }

        public bool Deleted { get; set; }

        public long Bytes { get; init; }
    }
}

/// <summary>Just enough MPEG-TS reading to find the video's keyframes and their times.</summary>
internal static class Ts188
{
    /// <summary>The PMT's PID, from a PAT packet's payload (bytes <paramref name="start"/> to <paramref name="end"/>).</summary>
    public static int PmtPid(byte[] b, int start, int end)
    {
        int t = start + 1 + b[start]; // after the pointer field
        if (t + 8 > end)
        {
            return -1;
        }

        int last = Math.Min(end, t + 3 + ((b[t + 1] & 0x0F) << 8 | b[t + 2]) - 4);
        for (int p = t + 8; p + 4 <= last; p += 4)
        {
            if ((b[p] << 8 | b[p + 1]) != 0)
            {
                return (b[p + 2] & 0x1F) << 8 | b[p + 3];
            }
        }

        return -1;
    }

    /// <summary>The first video stream's PID, from a PMT packet's payload.</summary>
    public static int VideoPid(byte[] b, int start, int end)
    {
        int t = start + 1 + b[start];
        if (t + 12 > end)
        {
            return -1;
        }

        int last = Math.Min(end, t + 3 + ((b[t + 1] & 0x0F) << 8 | b[t + 2]) - 4);
        int p = t + 12 + ((b[t + 10] & 0x0F) << 8 | b[t + 11]);
        while (p + 5 <= last)
        {
            // H.264, HEVC, MPEG-2 video.
            if (b[p] is 0x1B or 0x24 or 0x02)
            {
                return (b[p + 1] & 0x1F) << 8 | b[p + 2];
            }

            p += 5 + ((b[p + 3] & 0x0F) << 8 | b[p + 4]);
        }

        return -1;
    }

    /// <summary>The presentation time (90 kHz) of a PES that starts in this payload, if it has one.</summary>
    public static long? Pts(byte[] b, int start, int end)
    {
        int p = start;
        if (p + 14 > end || b[p] != 0 || b[p + 1] != 0 || b[p + 2] != 1 || (b[p + 7] & 0x80) == 0)
        {
            return null;
        }

        p += 9;
        return (long)(b[p] >> 1 & 7) << 30 | (long)b[p + 1] << 22 | (long)(b[p + 2] >> 1) << 15 | (long)b[p + 3] << 7 | (long)(b[p + 4] >> 1);
    }
}

/// <summary>Just enough ISO BMFF (MP4) reading to cut ffmpeg's fragmented output into timed segments.</summary>
internal static class Mp4
{
    /// <summary>The video track: its id, timescale and default sample duration (trex).</summary>
    internal sealed record Track(uint Id, uint Timescale, uint DefaultDuration);

    /// <summary>The video track described by a moov box.</summary>
    public static Track? VideoTrack(byte[] moov)
    {
        var trex = new Dictionary<uint, uint>();
        foreach ((int Start, int End) mvex in Children(moov, 8, moov.Length, "mvex"))
        {
            foreach ((int Start, int End) t in Children(moov, mvex.Start, mvex.End, "trex"))
            {
                trex[U32(moov, t.Start + 4)] = U32(moov, t.Start + 12);
            }
        }

        foreach ((int Start, int End) trak in Children(moov, 8, moov.Length, "trak"))
        {
            uint id = 0, timescale = 0;
            bool isVideo = false;
            foreach ((int Start, int End) tkhd in Children(moov, trak.Start, trak.End, "tkhd"))
            {
                id = U32(moov, tkhd.Start + (moov[tkhd.Start] == 1 ? 20 : 12));
            }

            foreach ((int Start, int End) mdia in Children(moov, trak.Start, trak.End, "mdia"))
            {
                foreach ((int Start, int End) hdlr in Children(moov, mdia.Start, mdia.End, "hdlr"))
                {
                    isVideo = hdlr.End - hdlr.Start >= 12 && Encoding.ASCII.GetString(moov, hdlr.Start + 8, 4) == "vide";
                }

                foreach ((int Start, int End) mdhd in Children(moov, mdia.Start, mdia.End, "mdhd"))
                {
                    timescale = U32(moov, mdhd.Start + (moov[mdhd.Start] == 1 ? 20 : 12));
                }
            }

            if (isVideo && id != 0 && timescale != 0)
            {
                return new Track(id, timescale, trex.GetValueOrDefault(id));
            }
        }

        return null;
    }

    /// <summary>How many seconds of video a moof box (one fragment) holds: its samples' durations added up.</summary>
    public static double VideoSeconds(byte[] moof, Track video)
    {
        ulong total = 0;
        foreach ((int Start, int End) traf in Children(moof, 8, moof.Length, "traf"))
        {
            uint id = 0, duration = video.DefaultDuration;
            foreach ((int Start, int End) tfhd in Children(moof, traf.Start, traf.End, "tfhd"))
            {
                uint flags = U32(moof, tfhd.Start) & 0xFFFFFF;
                id = U32(moof, tfhd.Start + 4);
                int p = tfhd.Start + 8;
                p += (flags & 0x1) != 0 ? 8 : 0; // base data offset
                p += (flags & 0x2) != 0 ? 4 : 0; // sample description index
                if ((flags & 0x8) != 0)
                {
                    duration = U32(moof, p);
                }
            }

            if (id != video.Id)
            {
                continue;
            }

            foreach ((int Start, int End) trun in Children(moof, traf.Start, traf.End, "trun"))
            {
                uint flags = U32(moof, trun.Start) & 0xFFFFFF;
                uint count = U32(moof, trun.Start + 4);
                int p = trun.Start + 8;
                p += (flags & 0x1) != 0 ? 4 : 0; // data offset
                p += (flags & 0x4) != 0 ? 4 : 0; // first sample flags
                if ((flags & 0x100) == 0)
                {
                    total += (ulong)count * duration;
                    continue;
                }

                // Per sample: duration, then size, flags and composition offset when present.
                int stride = 4 * BitOperations.PopCount(flags & 0xF00);
                for (uint i = 0; i < count; i++, p += stride)
                {
                    total += U32(moof, p);
                }
            }
        }

        return (double)total / video.Timescale;
    }

    /// <summary>
    /// The codecs of a moov box's tracks as RFC 6381 strings, joined with commas (as HLS's CODECS attribute takes
    /// them), and the video's size as "1920x1080". Null when a track's codec can't be named.
    /// </summary>
    public static (string? Codecs, string? Resolution) Codecs(byte[] moov)
    {
        try
        {
            var codecs = new List<string>();
            string? resolution = null;
            foreach ((int Start, int End) trak in Children(moov, 8, moov.Length, "trak"))
            {
                foreach ((int Start, int End) stsd in Descend(moov, trak, "mdia", "minf", "stbl", "stsd"))
                {
                    foreach ((string type, int start, int end) in Boxes(moov, stsd.Start + 8, stsd.End))
                    {
                        if (type is "hvc1" or "hev1" or "avc1" or "avc3")
                        {
                            resolution = string.Create(CultureInfo.InvariantCulture, $"{moov[start + 24] << 8 | moov[start + 25]}x{moov[start + 26] << 8 | moov[start + 27]}");
                            string? name = null;
                            foreach ((string inner, int cs, int ce) in Boxes(moov, start + 78, end))
                            {
                                name ??= inner == "hvcC" ? Hevc(type, moov, cs) : inner == "avcC" ? string.Create(CultureInfo.InvariantCulture, $"{type}.{moov[cs + 1]:X2}{moov[cs + 2]:X2}{moov[cs + 3]:X2}") : null;
                            }

                            codecs.Add(name ?? throw new InvalidDataException("No codec configuration."));
                        }
                        else if (type == "mp4a")
                        {
                            int aot = 2;
                            foreach ((string inner, int cs, int ce) in Boxes(moov, start + 28, end))
                            {
                                if (inner == "esds")
                                {
                                    aot = AudioObjectType(moov, cs + 4, ce) ?? aot;
                                }
                            }

                            codecs.Add("mp4a.40." + aot.ToString(CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            return (null, null);
                        }

                        break;
                    }
                }
            }

            return codecs.Count == 0 ? (null, null) : (string.Join(',', codecs), resolution);
        }
        catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// "hvc1.2.4.L120.90" from an hvcC box's contents (ISO/IEC 14496-15 annex E), but always with L, the main tier: an
    /// iPhone (iOS 18.7) given H150 for a high tier file asked for nothing more. Jellyfin's own HLS always says L too.
    /// </summary>
    private static string Hevc(string type, byte[] b, int c)
    {
        int space = b[c + 1] >> 6, profile = b[c + 1] & 0x1F;
        uint compatibility = U32(b, c + 2), reversed = 0;
        for (int i = 0; i < 32; i++)
        {
            reversed |= (compatibility >> i & 1) << (31 - i);
        }

        var sb = new StringBuilder(type).Append('.');
        if (space > 0)
        {
            sb.Append((char)('A' + space - 1));
        }

        sb.Append(profile.ToString(CultureInfo.InvariantCulture)).Append('.').Append(reversed.ToString("X", CultureInfo.InvariantCulture))
            .Append(".L").Append(b[c + 12].ToString(CultureInfo.InvariantCulture));
        int last = 5;
        while (last >= 0 && b[c + 6 + last] == 0)
        {
            last--;
        }

        for (int i = 0; i <= last; i++)
        {
            sb.Append('.').Append(b[c + 6 + i].ToString("X2", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    /// <summary>The AAC audio object type in an esds box's descriptors (2 = AAC-LC, 5 = HE-AAC...), if found.</summary>
    private static int? AudioObjectType(byte[] b, int p, int end)
    {
        while (p < end - 2)
        {
            int tag = b[p++], size = 0;
            for (int i = 0; i < 4; i++)
            {
                int x = b[p++];
                size = size << 7 | (x & 0x7F);
                if ((x & 0x80) == 0)
                {
                    break;
                }
            }

            switch (tag)
            {
                case 0x03: // ES descriptor: id, flags and what they announce, then the decoder config
                    int flags = b[p + 2];
                    p += 3 + ((flags & 0x80) != 0 ? 2 : 0);
                    p += (flags & 0x40) != 0 ? 1 + b[p] : 0;
                    p += (flags & 0x20) != 0 ? 2 : 0;
                    break;
                case 0x04: // decoder config: object type, stream type, buffer, bitrates, then the specific info
                    if (b[p] != 0x40)
                    {
                        return null;
                    }

                    p += 13;
                    break;
                case 0x05:
                    int aot = b[p] >> 3;
                    return aot == 31 ? 32 + ((b[p] & 7) << 3 | b[p + 1] >> 5) : aot;
                default:
                    p += size;
                    break;
            }
        }

        return null;
    }

    /// <summary>The boxes nested along a path of types under a box's contents.</summary>
    private static IEnumerable<(int Start, int End)> Descend(byte[] b, (int Start, int End) from, params string[] types)
    {
        IEnumerable<(int Start, int End)> level = [from];
        foreach (string type in types)
        {
            level = level.SelectMany(x => Children(b, x.Start, x.End, type)).ToList();
        }

        return level;
    }

    /// <summary>Every box directly inside bytes <paramref name="start"/> to <paramref name="end"/>, with its type and contents' bounds.</summary>
    private static IEnumerable<(string Type, int Start, int End)> Boxes(byte[] b, int start, int end)
    {
        int p = start;
        while (p <= end - 8)
        {
            long size = U32(b, p);
            if (size < 8 || size > end - p)
            {
                yield break;
            }

            yield return (Encoding.ASCII.GetString(b, p + 4, 4), p + 8, p + (int)size);
            p += (int)size;
        }
    }

    public static uint U32(byte[] b, int offset)
    {
        if (offset < 0 || offset > b.Length - 4)
        {
            throw new InvalidDataException("An MP4 box ended early.");
        }

        return (uint)(b[offset] << 24 | b[offset + 1] << 16 | b[offset + 2] << 8 | b[offset + 3]);
    }

    public static ulong U64(byte[] b, int offset) => (ulong)U32(b, offset) << 32 | U32(b, offset + 4);

    /// <summary>The boxes of one type directly inside bytes <paramref name="start"/> to <paramref name="end"/>, as their contents' bounds.</summary>
    private static IEnumerable<(int Start, int End)> Children(byte[] b, int start, int end, string type)
    {
        int p = start;
        while (p <= end - 8)
        {
            long size = U32(b, p);
            int head = 8;
            if (size == 1)
            {
                if (p > end - 16)
                {
                    yield break;
                }

                size = (long)U64(b, p + 8);
                head = 16;
            }
            else if (size == 0)
            {
                size = end - p;
            }

            if (size < head || size > end - p)
            {
                yield break;
            }

            if (b[p + 4] == type[0] && b[p + 5] == type[1] && b[p + 6] == type[2] && b[p + 7] == type[3])
            {
                yield return (p + head, p + (int)size);
            }

            p += (int)size;
        }
    }
}
