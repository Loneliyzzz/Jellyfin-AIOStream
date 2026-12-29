using System.Buffers.Binary;
using System.Globalization;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// A Matroska file's text and PGS (Blu-ray picture) subtitles, read straight from where its index says
/// each line is.
/// </summary>
/// <remarks>
/// mkvmerge (which muxes nearly every MKV release) indexes every subtitle block in the Cues, with the
/// block's cluster and its place inside it. So a track's lines cost a few small range requests each,
/// near the playhead first, instead of ffmpeg reading through the whole file (video and all) to reach
/// them. Files without that index fall back to ffmpeg (see <see cref="MediaTools.ExtractSubtitleAsync"/>).
/// </remarks>
public sealed class MkvSubtitles : IDisposable
{
    private const uint EbmlId = 0x1A45DFA3, SegmentId = 0x18538067, SeekHeadId = 0x114D9B74, InfoId = 0x1549A966, TracksId = 0x1654AE6B;
    private const uint CuesId = 0x1C53BB6B, AttachmentsId = 0x1941A469, ClusterId = 0x1F43B675;
    private const int HeadBytes = 512 * 1024;

    /// <summary>A cached start this long is used as it is rather than read up to <see cref="HeadBytes"/>.</summary>
    private const int MinCachedHead = 16 * 1024;
    private const int MaxElement = 64 * 1024 * 1024;
    private const int MaxAttachments = 160 * 1024 * 1024;

    /// <summary>Bytes read after a block's start: a line of text, with room for typesetting.</summary>
    private const int BlockRead = 4096;

    /// <summary>The same for PGS: one display set (its pictures, run-length coded) is mostly 5 to 40 KB.</summary>
    private const int PictureBlockRead = 64 * 1024;

    /// <summary>PGS kept in memory per track: past it, what lies far from the lines asked for goes.</summary>
    private const long MaxPictureBytes = 48L * 1024 * 1024;

    /// <summary>Blocks of one cluster closer than this are read together.</summary>
    private const int MergeGap = 96 * 1024;

    /// <summary>Longest single read of nearby blocks.</summary>
    private const int MergeSpan = 768 * 1024;

    private const int MaxFiles = 4;

    // Retain text across reopenings even after the four-file index cache rotates.
    // The ticket scopes each entry to the same source and server lifetime.
    private readonly MemoryCache _text = new(new MemoryCacheOptions { SizeLimit = 16 * 1024 * 1024 });

    /// <summary>Lines read are written to disk together, this long after the first of them.</summary>
    private static readonly TimeSpan SaveAfter = TimeSpan.FromSeconds(60);

    /// <summary>Tracks with lines not on disk yet, and the video they are of.</summary>
    private readonly ConcurrentDictionary<SubTrack, string> _unsaved = new();

    public void Dispose()
    {
        foreach (SubTrack track in _unsaved.Keys)
        {
            Save(track);
        }

        _text.Dispose();
    }

    private readonly SourceCache _cache;
    private readonly SubtitleStore _store;
    private readonly ILogger<MkvSubtitles> _log;
    private readonly ConcurrentDictionary<string, Opened> _files = new();

    public MkvSubtitles(SourceCache cache, SubtitleStore store, ILogger<MkvSubtitles> log)
    {
        _store = store;
        _cache = cache;
        _log = log;
    }

    /// <summary>
    /// The file's subtitle track number <paramref name="index"/> (counted among subtitle tracks, as ffprobe
    /// lists them), or null when it can't be read this way: not Matroska, no index of its lines, or a
    /// codec that is neither text nor PGS.
    /// </summary>
    public async Task<SubTrack?> TrackAsync(StreamTicket ticket, int index, string? probedCodec, CancellationToken ct)
    {
        MkvFile? file = await FileAsync(ticket, ct).ConfigureAwait(false);
        if (file == null || index < 0 || index >= file.Subtitles.Count)
        {
            return null;
        }

        SubTrack track = file.Subtitles[index];
        if (track.Kind == null || track.Encrypted || track.CompAlgo is not (-1 or 0 or 3))
        {
            return null;
        }

        // ffprobe's order should match the file's; if a track was skipped somewhere, don't show the wrong one.
        if (probedCodec != null && !CodecMatches(track.Kind, probedCodec))
        {
            _log.LogInformation("AIO Stream: subtitle track {Index} is {Codec} in the file but {Probed} to ffprobe; reading it with ffmpeg", index, track.Codec, probedCodec);
            return null;
        }

        // Without the place of each block inside its cluster, the whole cluster (mostly video) would be read.
        int placed = track.Cues.Count(c => c.Rel >= 0);
        if (track.Cues.Count == 0 || placed < track.Cues.Count * 0.9)
        {
            return null;
        }

        return track;
    }

    /// <summary>The lines of <paramref name="track"/> that start from <paramref name="fromMs"/> up to <paramref name="toMs"/>.</summary>
    /// <param name="over">Also the lines that began more than 10 s (the page's window) before and are still showing: signs can stay for minutes.</param>
    /// <param name="background">Lines far from the playhead: read a few at a time, so lines the viewer is about to see don't wait behind them.</param>
    /// <returns>The lines, and how many couldn't be read (worth asking again later).</returns>
    public async Task<(List<SubLine> Lines, int Missing)> LinesAsync(StreamTicket ticket, SubTrack track, long fromMs, long toMs, bool over, bool background, CancellationToken ct)
    {
        MkvFile? file = await FileAsync(ticket, ct).ConfigureAwait(false);
        if (file == null)
        {
            return ([], 0);
        }

        List<Cue> cues = track.Cues;
        int lo = LowerBound(cues, fromMs);
        var asked = new List<Cue>();
        if (over)
        {
            asked.AddRange(cues.Take(lo).Where(c => c.TimeMs < fromMs - 10_000 && c.DurationMs > 0 && c.TimeMs + c.DurationMs > fromMs));
        }

        for (int i = lo; i < cues.Count && cues[i].TimeMs < toMs; i++)
        {
            asked.Add(cues[i]);
        }

        LoadSaved(file, track);
        int blockRead = track.Kind == "pgs" ? PictureBlockRead : BlockRead;
        var wanted = new List<Cue>();
        foreach (Cue cue in asked)
        {
            if (cue.Rel >= 0 && !track.Lines.ContainsKey(cue.Key))
            {
                if (track.Kind != "pgs" && _text.TryGetValue((ticket.Id, track.Number, cue.Key, cue.TimeMs), out SubLine? cached))
                {
                    track.Lines.TryAdd(cue.Key, cached);
                }
                else
                {
                    wanted.Add(cue);
                }
            }
        }

        if (wanted.Count > 0)
        {
            var runs = new List<List<Cue>>();
            foreach (IGrouping<long, Cue> cluster in wanted.GroupBy(c => c.Cluster))
            {
                List<Cue>? run = null;
                foreach (Cue cue in cluster.OrderBy(c => c.Rel))
                {
                    if (run == null || cue.Rel - run[^1].Rel > MergeGap || cue.Rel - run[0].Rel + blockRead > MergeSpan)
                    {
                        run = [];
                        runs.Add(run);
                    }

                    run.Add(cue);
                }
            }

            SemaphoreSlim gate = background ? file.BackgroundReads : file.Reads;
            await Task.WhenAll(runs.Select(run => ReadRunAsync(ticket, file, track, run, blockRead, gate, ct))).ConfigureAwait(false);
            if (track.PictureBytes > MaxPictureBytes)
            {
                ForgetFarPictures(track, fromMs, toMs);
            }

            SaveLater(file, track);
        }

        var lines = new List<SubLine>();
        int missing = 0;
        foreach (Cue cue in asked)
        {
            if (track.Lines.TryGetValue(cue.Key, out SubLine? line))
            {
                if (line != null)
                {
                    lines.Add(line);
                }
            }
            else if (cue.Rel >= 0)
            {
                missing++;
            }
        }

        return (lines, missing);
    }

    /// <summary>Takes the track's lines kept on disk, once. Pictures aren't kept: they run to tens of MB a film.</summary>
    private void LoadSaved(MkvFile file, SubTrack track)
    {
        if (file.StoreKey == null || track.Kind == "pgs")
        {
            return;
        }

        lock (track)
        {
            if (track.SavedLoaded)
            {
                return;
            }

            track.SavedLoaded = true;
            Dictionary<long, SubLine> saved = _store.Load(file.StoreKey, track.Number);
            foreach (Cue cue in track.Cues)
            {
                if (saved.TryGetValue(cue.Key, out SubLine? line) && line.StartMs == cue.TimeMs)
                {
                    track.Lines.TryAdd(cue.Key, line);
                }
            }

            if (saved.Count > 0)
            {
                _log.LogInformation("AIO Stream: {Count} of {Total} subtitle lines were kept from before", track.Lines.Count, track.Count);
            }
        }
    }

    private void SaveLater(MkvFile file, SubTrack track)
    {
        if (file.StoreKey == null || track.Kind == "pgs" || !_unsaved.TryAdd(track, file.StoreKey))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(SaveAfter).ConfigureAwait(false);
            Save(track);
        });
    }

    private void Save(SubTrack track)
    {
        // Removed first: lines read from here on start a save of their own.
        if (_unsaved.TryRemove(track, out string? key))
        {
            _store.Save(key, track.Number, track.Lines.Where(l => l.Value != null).ToDictionary(l => l.Key, l => l.Value!));
        }
    }

    /// <summary>
    /// Drops the PGS display sets more than ten minutes from the lines just asked for: a film's pictures run
    /// to tens of MB, and the page asks only for those near the playhead. They are read again if needed.
    /// </summary>
    private static void ForgetFarPictures(SubTrack track, long fromMs, long toMs)
    {
        const long Keep = 10 * 60 * 1000;
        foreach (var entry in track.Lines)
        {
            if (entry.Value?.Data is byte[] data && (entry.Value.StartMs < fromMs - Keep || entry.Value.StartMs > toMs + Keep)
                && track.Lines.TryRemove(entry.Key, out _))
            {
                track.AddPictureBytes(-data.Length);
            }
        }
    }

    /// <summary>The fonts attached to the file (read once, all together: a few MB in one request).</summary>
    public async Task<FontSet?> FontsAsync(StreamTicket ticket, CancellationToken ct)
    {
        MkvFile? file = await FileAsync(ticket, ct).ConfigureAwait(false);
        if (file == null)
        {
            return null;
        }

        Task<FontSet?> task;
        lock (file)
        {
            task = file.Fonts ??= ReadFontsAsync(ticket, file);
        }

        FontSet? fonts = await task.WaitAsync(ct).ConfigureAwait(false);
        if (_fontIn.Count > 5000)
        {
            _fontIn.Clear();
        }

        // The file asked about last is the one playing: its fonts are at hand, another's with the same ones may not be.
        foreach (string hash in fonts?.Hashes ?? [])
        {
            _fontIn[hash] = ticket;
        }

        return fonts;
    }

    /// <summary>A file each font seen is attached to, by the font's hash.</summary>
    private readonly ConcurrentDictionary<string, StreamTicket> _fontIn = new(StringComparer.Ordinal);

    /// <summary>An attached font by its hash (as <see cref="FontsAsync"/> gave it out), as it's to be sent; null when it isn't known.</summary>
    public async Task<(byte[] Data, bool Gzip)?> FontAsync(string hash, bool gzip, CancellationToken ct)
    {
        FontSet? fonts = _fontIn.TryGetValue(hash, out StreamTicket? ticket) ? await FontsAsync(ticket, ct).ConfigureAwait(false) : null;
        return fonts?.Find(hash) is int file and >= 0 ? fonts.Sent(file, gzip) : null;
    }

    /// <summary>
    /// Starts reading the file's index, and with <paramref name="fonts"/> its attached fonts when it has
    /// ASS subtitles, without waiting: called while the file is probed, so that by the time the page has
    /// picked a subtitle track (after the probe) the slow part is already done. With <paramref name="startMs"/>
    /// the lines where playback starts are read too (see <see cref="ReadOpeningLinesAsync"/>).
    /// </summary>
    /// <param name="language">The subtitle language the page will likely pick (ISO 639-2, as the file's tracks give it).</param>
    public void Warm(StreamTicket ticket, bool fonts, long? startMs = null, string? language = null)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // The probe reads the start of the file first: use its copy instead of a second request.
                await _cache.WaitForHeadAsync(ticket, HeadBytes, TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
                MkvFile? file = await FileAsync(ticket, CancellationToken.None).ConfigureAwait(false);
                if (file == null)
                {
                    return;
                }

                var work = new List<Task>();
                if (fonts && file.HasAttachments && file.Subtitles.Any(t => t.Kind == "ass"))
                {
                    work.Add(FontsAsync(ticket, CancellationToken.None));
                }

                if (startMs is long from)
                {
                    work.Add(ReadOpeningLinesAsync(ticket, file, Math.Max(0, from), language));
                }

                await Task.WhenAll(work).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Only a head start: the page's own requests try again and report what went wrong.
                _log.LogDebug(ex, "AIO Stream: reading the subtitle index ahead failed");
            }
        });
    }

    /// <summary>
    /// The lines of the 20 seconds from where playback starts, for the tracks the page will likely show (those
    /// in its language, else the first two). Its first requests for lines then cost no round trip to the source,
    /// so the opening lines are there by the time the picture is.
    /// </summary>
    private async Task ReadOpeningLinesAsync(StreamTicket ticket, MkvFile file, long fromMs, string? language)
    {
        const int MaxTracks = 2;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var readable = new List<SubTrack>();
        for (int i = 0; i < file.Subtitles.Count; i++)
        {
            if (await TrackAsync(ticket, i, null, cts.Token).ConfigureAwait(false) is SubTrack track)
            {
                readable.Add(track);
            }
        }

        List<SubTrack> wanted = readable.Where(t => !string.IsNullOrEmpty(language) && string.Equals(t.Language, language, StringComparison.OrdinalIgnoreCase)).ToList();
        if (wanted.Count == 0)
        {
            wanted = readable;
        }

        // The page asks for lines in windows of 10 s from a multiple of 10 s (IX_SPAN): its first two.
        long from = fromMs - (fromMs % 10_000);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // Reserve foreground read slots for the track actually selected by the viewer.
        await Task.WhenAll(wanted.Take(MaxTracks).Select(t => LinesAsync(ticket, t, from, from + 20_000, false, true, cts.Token))).ConfigureAwait(false);
        _log.LogInformation(
            "AIO Stream: read the opening subtitle lines ({From:0} s on) of {Tracks} in {Seconds:0.0} s",
            from / 1000.0,
            string.Join(", ", wanted.Take(MaxTracks).Select(t => t.Codec + " " + t.Language)),
            clock.Elapsed.TotalSeconds);
    }

    // ---------------------------------------------------------------- opening

    private async Task<MkvFile?> FileAsync(StreamTicket ticket, CancellationToken ct)
    {
        Opened opened = _files.GetOrAdd(ticket.Id, _ => new Opened());
        opened.Used = DateTime.UtcNow;
        Task<MkvFile?> task;
        lock (opened)
        {
            task = opened.File ??= OpenSafeAsync(ticket, opened);
        }

        if (_files.Count > MaxFiles)
        {
            foreach (var old in _files.OrderBy(kv => kv.Value.Used).Take(_files.Count - MaxFiles).ToList())
            {
                _files.TryRemove(old.Key, out _);
            }
        }

        MkvFile? file = await task.WaitAsync(ct).ConfigureAwait(false);
        if (file == null && opened.Failed && DateTime.UtcNow - opened.Created > TimeSpan.FromSeconds(15))
        {
            // A read that failed (not a file without an index) gets another go later.
            _files.TryRemove(ticket.Id, out _);
        }

        return file;
    }

    private async Task<MkvFile?> OpenSafeAsync(StreamTicket ticket, Opened opened)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            MkvFile? file = await OpenAsync(ticket, cts.Token).ConfigureAwait(false);
            if (file != null)
            {
                _log.LogInformation(
                    "AIO Stream: read the subtitle index of {File} in {Seconds:0.0} s (start {Head:0.0} s, then {Reads}): {Tracks}",
                    ticket.Filename ?? "the stream",
                    clock.Elapsed.TotalSeconds,
                    file.HeadSeconds,
                    file.OpenReads.Length > 0 ? file.OpenReads : "nothing more",
                    string.Join(", ", file.Subtitles.Select(t => $"{t.Codec} {t.Cues.Count} lines")));
            }

            return file;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidDataException)
        {
            _log.LogInformation("AIO Stream: couldn't read the subtitle index: {Message}", ex.Message);
            opened.Failed = true;

            return null;
        }
    }

    private async Task<MkvFile?> OpenAsync(StreamTicket ticket, CancellationToken ct)
    {
        // What of the start is cached already (by the probe) is enough when it's a fair amount: elements past
        // it are read when needed. With fonts at the start that's everything up to them, where the probe stops.
        var headClock = System.Diagnostics.Stopwatch.StartNew();
        int cached = _cache.CachedHeadLength(ticket);
        byte[] head = await _cache.ReadAsync(ticket, 0, cached >= MinCachedHead ? Math.Min(HeadBytes, cached) : HeadBytes, ct).ConfigureAwait(false);
        double headSeconds = headClock.Elapsed.TotalSeconds;
        var reader = new Reader(this, ticket, head);
        if (!Ebml.Header(head, 0, head.Length, out uint id, out long size, out int hl) || id != EbmlId || size < 0)
        {
            return null;
        }

        long pos = hl + size;
        string? docType = null;
        foreach (var el in Ebml.Children(head, hl, (int)Math.Min(pos, head.Length)))
        {
            if (el.Id == 0x4282)
            {
                docType = Ebml.Str(head, el.Data, el.End);
            }
        }

        if (docType is not ("matroska" or "webm"))
        {
            return null;
        }

        var segment = await reader.HeaderAsync(pos, ct).ConfigureAwait(false);
        if (segment == null || segment.Value.Id != SegmentId)
        {
            return null;
        }

        long segStart = segment.Value.Data;
        long segEnd = segment.Value.Size < 0 ? long.MaxValue : segStart + segment.Value.Size;
        var file = new MkvFile { SegmentStart = segStart, HeadSeconds = headSeconds, StoreKey = SubtitleStore.KeyOf(_cache.SizeOf(ticket), head) };
        var seeks = new Dictionary<uint, long>();
        long? tracksAt = null, infoAt = null, cuesAt = null;
        var seekHeads = new Queue<long>();
        var visited = new HashSet<long>();

        // The top level up to the first cluster. First only as far as the head reaches: every element past
        // it costs a request (after attachments near the start, one round trip each), and the SeekHead found
        // here says where the rest is. Files without one are walked further below.
        pos = segStart;
        bool walkEnded = false;
        async Task WalkAsync(bool pastHead)
        {
            for (int n = 0; n < 256 && pos < segEnd; n++)
            {
                if (!pastHead && pos + 12 > head.Length)
                {
                    return;
                }

                var el = await reader.HeaderAsync(pos, ct).ConfigureAwait(false);
                if (el == null || el.Value.Id == ClusterId)
                {
                    walkEnded = true;
                    return;
                }

                (uint eid, long data, long esize) = el.Value;
                switch (eid)
                {
                    case SeekHeadId: seekHeads.Enqueue(pos - segStart); break;
                    case InfoId: infoAt ??= pos - segStart; break;
                    case TracksId: tracksAt ??= pos - segStart; break;
                    case CuesId: cuesAt ??= pos - segStart; break;
                    case AttachmentsId: file.AttachmentsAt = data; file.AttachmentsSize = esize; break;
                }

                if (esize < 0)
                {
                    walkEnded = true;
                    return;
                }

                pos = data + esize;
            }

            walkEnded = true;
        }

        async Task ReadSeekHeadsAsync()
        {
            while (seekHeads.Count > 0)
            {
                long at = seekHeads.Dequeue();
                if (!visited.Add(at))
                {
                    continue;
                }

                byte[]? body = await reader.ElementAsync(segStart + at, SeekHeadId, 1024 * 1024, ct).ConfigureAwait(false);
                if (body == null)
                {
                    continue;
                }

                foreach (var seek in Ebml.Children(body, 0, body.Length).Where(c => c.Id == 0x4DBB))
                {
                    uint sid = 0;
                    long spos = -1;
                    foreach (var f in Ebml.Children(body, seek.Data, seek.End))
                    {
                        if (f.Id == 0x53AB)
                        {
                            sid = (uint)Ebml.UInt(body, f.Data, f.End);
                        }
                        else if (f.Id == 0x53AC)
                        {
                            spos = (long)Ebml.UInt(body, f.Data, f.End);
                        }
                    }

                    if (spos < 0)
                    {
                        continue;
                    }

                    if (sid == SeekHeadId)
                    {
                        seekHeads.Enqueue(spos);
                    }
                    else
                    {
                        seeks.TryAdd(sid, spos);
                    }
                }
            }

            infoAt ??= seeks.TryGetValue(InfoId, out long i1) ? i1 : null;
            tracksAt ??= seeks.TryGetValue(TracksId, out long t1) ? t1 : null;
            cuesAt ??= seeks.TryGetValue(CuesId, out long c1) ? c1 : null;
        }

        await WalkAsync(false).ConfigureAwait(false);
        await ReadSeekHeadsAsync().ConfigureAwait(false);
        if (!walkEnded && (tracksAt == null || cuesAt == null))
        {
            // No SeekHead (or it doesn't list them): walk on past the head after all.
            await WalkAsync(true).ConfigureAwait(false);
            await ReadSeekHeadsAsync().ConfigureAwait(false);
        }

        // Where the attachments are is looked up when the fonts are read (ReadFontsAsync), not here.
        if (file.AttachmentsAt < 0 && seeks.TryGetValue(AttachmentsId, out long a1))
        {
            file.AttachmentsSeek = segStart + a1;
        }

        if (tracksAt == null || cuesAt == null)
        {
            return null;
        }

        double msPerTick = 1;
        if (infoAt != null && await reader.ElementAsync(segStart + infoAt.Value, InfoId, 1024 * 1024, ct).ConfigureAwait(false) is byte[] info)
        {
            foreach (var f in Ebml.Children(info, 0, info.Length))
            {
                if (f.Id == 0x2AD7B1)
                {
                    ulong scale = Ebml.UInt(info, f.Data, f.End);
                    if (scale > 0)
                    {
                        msPerTick = scale / 1_000_000.0;
                    }
                }
            }
        }

        file.MsPerTick = msPerTick;
        byte[]? tracks = await reader.ElementAsync(segStart + tracksAt.Value, TracksId, MaxElement, ct).ConfigureAwait(false);
        if (tracks == null)
        {
            return null;
        }

        foreach (var entry in Ebml.Children(tracks, 0, tracks.Length).Where(c => c.Id == 0xAE))
        {
            if (ParseTrack(tracks, entry.Data, entry.End) is SubTrack track)
            {
                file.Subtitles.Add(track);
            }
        }

        if (file.Subtitles.Count == 0)
        {
            return null;
        }

        byte[]? cues = await reader.ElementAsync(segStart + cuesAt.Value, CuesId, MaxElement, ct).ConfigureAwait(false);
        if (cues == null)
        {
            return null;
        }

        var byNumber = file.Subtitles.ToDictionary(t => t.Number);
        foreach (var point in Ebml.Children(cues, 0, cues.Length).Where(c => c.Id == 0xBB))
        {
            long time = -1;
            foreach (var f in Ebml.Children(cues, point.Data, point.End))
            {
                if (f.Id == 0xB3)
                {
                    time = (long)Ebml.UInt(cues, f.Data, f.End);
                }
            }

            foreach (var tp in Ebml.Children(cues, point.Data, point.End).Where(c => c.Id == 0xB7))
            {
                ulong number = 0;
                long cluster = -1, rel = -1, duration = -1;
                foreach (var f in Ebml.Children(cues, tp.Data, tp.End))
                {
                    switch (f.Id)
                    {
                        case 0xF7: number = Ebml.UInt(cues, f.Data, f.End); break;
                        case 0xF1: cluster = (long)Ebml.UInt(cues, f.Data, f.End); break;
                        case 0xF0: rel = (long)Ebml.UInt(cues, f.Data, f.End); break;
                        case 0xB2: duration = (long)Ebml.UInt(cues, f.Data, f.End); break;
                    }
                }

                if (time >= 0 && cluster >= 0 && byNumber.TryGetValue(number, out SubTrack? track))
                {
                    track.Cues.Add(new Cue(
                        (long)Math.Round(time * msPerTick),
                        segStart + cluster,
                        rel,
                        duration >= 0 ? (long)Math.Round(duration * msPerTick) : -1));
                }
            }
        }

        foreach (SubTrack track in file.Subtitles)
        {
            track.Cues.Sort((a, b) => a.TimeMs != b.TimeMs ? a.TimeMs.CompareTo(b.TimeMs) : a.Key.CompareTo(b.Key));
            track.Cues = track.Cues.Where((c, i) => i == 0 || c.Key != track.Cues[i - 1].Key).ToList();
            track.MsPerTick = msPerTick;
        }

        file.OpenReads = string.Join(", ", reader.Reads);
        return file;
    }

    private static SubTrack? ParseTrack(byte[] b, int start, int end)
    {
        ulong number = 0, type = 0;
        string codec = string.Empty, lang = "eng", name = string.Empty;
        byte[]? priv = null;
        int algo = -1;
        byte[]? settings = null;
        bool encrypted = false;
        foreach (var f in Ebml.Children(b, start, end))
        {
            switch (f.Id)
            {
                case 0xD7: number = Ebml.UInt(b, f.Data, f.End); break;
                case 0x83: type = Ebml.UInt(b, f.Data, f.End); break;
                case 0x86: codec = Ebml.Str(b, f.Data, f.End); break;
                case 0x63A2: priv = b[f.Data..f.End]; break;
                case 0x22B59C: lang = Ebml.Str(b, f.Data, f.End); break;
                case 0x536E: name = Ebml.Str(b, f.Data, f.End); break;
                case 0x6D80:
                    foreach (var enc in Ebml.Children(b, f.Data, f.End).Where(c => c.Id == 0x6240))
                    {
                        foreach (var g in Ebml.Children(b, enc.Data, enc.End))
                        {
                            if (g.Id == 0x5033 && Ebml.UInt(b, g.Data, g.End) != 0)
                            {
                                encrypted = true;
                            }
                            else if (g.Id == 0x5035)
                            {
                                encrypted = true;
                            }
                            else if (g.Id == 0x5034)
                            {
                                algo = 0;
                                foreach (var h in Ebml.Children(b, g.Data, g.End))
                                {
                                    if (h.Id == 0x4254)
                                    {
                                        algo = (int)Ebml.UInt(b, h.Data, h.End);
                                    }
                                    else if (h.Id == 0x4255)
                                    {
                                        settings = b[h.Data..h.End];
                                    }
                                }
                            }
                        }
                    }

                    break;
            }
        }

        if (type != 0x11)
        {
            return null;
        }

        string? kind = codec switch
        {
            "S_TEXT/ASS" or "S_TEXT/SSA" or "S_ASS" or "S_SSA" => "ass",
            "S_TEXT/UTF8" or "S_TEXT/ASCII" => "srt",
            "S_TEXT/WEBVTT" => "vtt",
            "S_HDMV/PGS" => "pgs",
            _ => null,
        };

        string? header = null;
        if (priv != null && kind == "ass")
        {
            header = Encoding.UTF8.GetString(Decompress(priv, algo, settings, header: true) ?? priv).TrimEnd('\0');
        }

        return new SubTrack
        {
            Number = number,
            Codec = codec,
            Kind = kind,
            Header = header,
            Language = lang,
            Name = name,
            CompAlgo = algo,
            CompSettings = settings,
            Encrypted = encrypted,
        };
    }

    private static bool CodecMatches(string kind, string probed) => kind switch
    {
        "ass" => probed is "ass" or "ssa",
        "srt" => probed is "subrip" or "srt" or "text",
        "vtt" => probed is "webvtt",
        "pgs" => probed is "hdmv_pgs_subtitle",
        _ => false,
    };

    // ---------------------------------------------------------------- lines

    private async Task ReadRunAsync(StreamTicket ticket, MkvFile file, SubTrack track, List<Cue> run, int blockRead, SemaphoreSlim gate, CancellationToken ct)
    {
        long cluster = run[0].Cluster;
        bool known = file.ClusterHeads.TryGetValue(cluster, out int head);
        long first = run[0].Rel, last = run[^1].Rel;

        // The block's place counts from the end of the cluster's own header (4 bytes of id and 1 to 8 of size).
        // Unless that's known already, read from the earliest it can be, and from the cluster's start when near.
        bool fromCluster = !known && first < MergeGap;
        long from = fromCluster ? cluster : cluster + (known ? head : 5) + first;
        long to = cluster + (known ? head : 12) + last + blockRead;
        byte[] bytes;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bytes = await _cache.ReadAsync(ticket, from, (int)(to - from), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            _log.LogDebug("AIO Stream: subtitle read failed: {Message}", ex.Message);
            return;
        }
        finally
        {
            gate.Release();
        }

        if (!known)
        {
            head = fromCluster ? ClusterHeaderLength(bytes) : FindHeaderLength(bytes, from, cluster, run[0], track);
            if (head <= 0)
            {
                // Not where the index says: leave these lines out rather than ask again and again.
                foreach (Cue cue in run)
                {
                    track.Lines.TryAdd(cue.Key, null);
                }

                return;
            }

            file.ClusterHeads[cluster] = head;
        }

        foreach (Cue cue in run)
        {
            long at = cluster + head + cue.Rel;
            int offset = (int)(at - from);
            BlockResult block = ParseBlock(bytes, offset, track.Number);
            if (block.NeedEnd > 0)
            {
                // A long line (typesetting): read the whole block.
                long blockEnd = from + block.NeedEnd;
                if (blockEnd - at > 4 * 1024 * 1024)
                {
                    track.Lines.TryAdd(cue.Key, null);
                    continue;
                }

                byte[] whole;
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    whole = await _cache.ReadAsync(ticket, at, (int)(blockEnd - at), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    continue;
                }
                finally
                {
                    gate.Release();
                }

                block = ParseBlock(whole, 0, track.Number);
            }

            SubLine? line = block.Ok ? MakeLine(track, cue, block) : null;
            if (!track.Lines.TryAdd(cue.Key, line) || line == null)
            {
                continue;
            }

            if (line.Data == null)
            {
                _text.Set((ticket.Id, track.Number, cue.Key, cue.TimeMs), line, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(12),
                    Size = 320L + 2L * line.Text.Length,
                });
            }
            else
            {
                track.AddPictureBytes(line.Data.Length);
            }
        }
    }

    private static SubLine? MakeLine(SubTrack track, Cue cue, BlockResult block)
    {
        byte[]? data = Decompress(block.Payload!, track.CompAlgo, track.CompSettings, header: false);
        if (data == null)
        {
            return null;
        }

        if (track.Kind == "pgs")
        {
            // A display set: what shows from its time until the next one (often one that clears the screen),
            // so a duration is passed on only when the file gives one.
            long length = block.Duration > 0 ? (long)Math.Round(block.Duration * track.MsPerTick) : cue.DurationMs > 0 ? cue.DurationMs : 0;
            return data.Length >= 3 ? new SubLine(cue.TimeMs, length, string.Empty, data) : null;
        }

        string text = Encoding.UTF8.GetString(data).TrimEnd('\0', '\r', '\n', ' ');
        if (text.Length == 0)
        {
            return null;
        }

        long duration = block.Duration >= 0 ? (long)Math.Round(block.Duration * track.MsPerTick) : cue.DurationMs >= 0 ? cue.DurationMs : 5000;
        return new SubLine(cue.TimeMs, Math.Max(1, duration), text);
    }

    private static int ClusterHeaderLength(byte[] b)
        => Ebml.Header(b, 0, b.Length, out uint id, out _, out int length) && id == ClusterId ? length : -1;

    /// <summary>The cluster header length (5 to 12) that puts a block of this track where the index says.</summary>
    private static int FindHeaderLength(byte[] b, long from, long cluster, Cue cue, SubTrack track)
    {
        for (int head = 5; head <= 12; head++)
        {
            long offset = cluster + head + cue.Rel - from;
            if (offset >= 0 && offset < b.Length)
            {
                BlockResult r = ParseBlock(b, (int)offset, track.Number);
                if (r.Ok || r.NeedEnd > 0)
                {
                    return head;
                }
            }
        }

        return -1;
    }

    private readonly record struct BlockResult(bool Ok, byte[]? Payload, long Duration, long NeedEnd);

    /// <summary>A SimpleBlock or BlockGroup of track <paramref name="number"/> at <paramref name="offset"/>.</summary>
    private static BlockResult ParseBlock(byte[] b, int offset, ulong number)
    {
        if (!Ebml.Header(b, offset, b.Length, out uint id, out long size, out int hl) || size < 4 || size > 16 * 1024 * 1024 || id is not (0xA0 or 0xA3))
        {
            return default;
        }

        long end = offset + hl + size;
        if (end > b.Length)
        {
            // Check what can be checked before asking for the rest.
            int blockAt = offset + hl;
            if (id == 0xA0)
            {
                if (!Ebml.Header(b, blockAt, b.Length, out uint inner, out _, out int ihl) || inner != 0xA1)
                {
                    return default;
                }

                blockAt += ihl;
            }

            return Ebml.Vint(b, blockAt, b.Length, out long track, out _) && (ulong)track == number ? new BlockResult(false, null, -1, end) : default;
        }

        int blockStart, blockEnd;
        long duration = -1;
        if (id == 0xA3)
        {
            blockStart = offset + hl;
            blockEnd = (int)end;
        }
        else
        {
            blockStart = -1;
            blockEnd = -1;
            foreach (var f in Ebml.Children(b, offset + hl, (int)end))
            {
                if (f.Id == 0xA1)
                {
                    blockStart = f.Data;
                    blockEnd = f.End;
                }
                else if (f.Id == 0x9B)
                {
                    duration = (long)Ebml.UInt(b, f.Data, f.End);
                }
            }

            if (blockStart < 0)
            {
                return default;
            }
        }

        if (!Ebml.Vint(b, blockStart, blockEnd, out long trackNumber, out int tl) || (ulong)trackNumber != number || blockStart + tl + 3 > blockEnd)
        {
            return default;
        }

        byte flags = b[blockStart + tl + 2];
        if ((flags & 0x06) != 0)
        {
            return default; // laced: never used for text
        }

        return new BlockResult(true, b[(blockStart + tl + 3)..blockEnd], duration, 0);
    }

    private static byte[]? Decompress(byte[] data, int algo, byte[]? settings, bool header)
    {
        switch (algo)
        {
            case -1:
                return data;
            case 0:
                try
                {
                    using var input = new MemoryStream(data);
                    using var z = new ZLibStream(input, CompressionMode.Decompress);
                    using var output = new MemoryStream();
                    z.CopyTo(output);
                    return output.ToArray();
                }
                catch (InvalidDataException)
                {
                    return null;
                }

            case 3:
                // Header stripping applies to frames only.
                return header || settings == null ? data : [.. settings, .. data];
            default:
                return null;
        }
    }

    private static int LowerBound(List<Cue> cues, long ms)
    {
        int lo = 0, hi = cues.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (cues[mid].TimeMs < ms)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    // ---------------------------------------------------------------- fonts

    private async Task<FontSet?> ReadFontsAsync(StreamTicket ticket, MkvFile file)
    {
        var set = new FontSet();
        if (file.AttachmentsAt < 0 && file.AttachmentsSeek > 0)
        {
            try
            {
                using var hcts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                byte[] h = await _cache.ReadAsync(ticket, file.AttachmentsSeek, 16, hcts.Token).ConfigureAwait(false);
                if (Ebml.Header(h, 0, h.Length, out uint aid, out long asize, out int ahl) && aid == AttachmentsId && asize >= 0)
                {
                    file.AttachmentsAt = file.AttachmentsSeek + ahl;
                    file.AttachmentsSize = asize;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                _log.LogInformation("AIO Stream: couldn't find the file's fonts: {Message}", ex.Message);
                lock (file)
                {
                    file.Fonts = null; // try again next time
                }

                return null;
            }
        }

        if (file.AttachmentsAt < 0 || file.AttachmentsSize <= 0)
        {
            return set;
        }

        if (file.AttachmentsSize > MaxAttachments)
        {
            _log.LogInformation("AIO Stream: the file's fonts ({Size} MB) are too big to load", file.AttachmentsSize / 1024 / 1024);
            return set;
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        byte[] b;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            b = await _cache.ReadAsync(ticket, file.AttachmentsAt, (int)file.AttachmentsSize, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            _log.LogInformation("AIO Stream: couldn't read the file's fonts: {Message}", ex.Message);
            lock (file)
            {
                file.Fonts = null; // try again next time
            }

            return null;
        }

        foreach (var att in Ebml.Children(b, 0, b.Length).Where(c => c.Id == 0x61A7))
        {
            string fileName = string.Empty, mime = string.Empty;
            int dataAt = -1, dataEnd = -1;
            foreach (var f in Ebml.Children(b, att.Data, att.End))
            {
                switch (f.Id)
                {
                    case 0x466E: fileName = Ebml.Str(b, f.Data, f.End); break;
                    case 0x4660: mime = Ebml.Str(b, f.Data, f.End); break;
                    case 0x465C: dataAt = f.Data; dataEnd = f.End; break;
                }
            }

            string ext = Path.GetExtension(fileName).ToLowerInvariant();
            bool font = mime.Contains("font", StringComparison.OrdinalIgnoreCase) || mime.Contains("truetype", StringComparison.OrdinalIgnoreCase)
                        || mime.Contains("opentype", StringComparison.OrdinalIgnoreCase) || ext is ".ttf" or ".otf" or ".ttc" or ".otc";
            if (!font || dataAt < 0 || dataEnd <= dataAt)
            {
                continue;
            }

            byte[] data = b[dataAt..dataEnd];
            int at = set.Add(data);
            foreach (FontNames.Face face in FontNames.Read(data))
            {
                set.Faces.Add(new FontFace(at, face.Family, face.Names, face.Weight, face.Italic));
            }
        }

        _log.LogInformation("AIO Stream: read {Count} attached fonts ({Size:0.0} MB) in {Seconds:0.0} s", set.Data.Count, b.Length / 1048576.0, clock.Elapsed.TotalSeconds);
        return set;
    }

    // ---------------------------------------------------------------- types

    private sealed class Opened
    {
        public Task<MkvFile?>? File { get; set; }

        public DateTime Created { get; } = DateTime.UtcNow;

        public DateTime Used { get; set; } = DateTime.UtcNow;

        public bool Failed { get; set; }
    }

    /// <summary>Reads elements by their position in the file, from the head when it holds them.</summary>
    private sealed class Reader
    {
        private readonly MkvSubtitles _owner;
        private readonly StreamTicket _ticket;
        private readonly byte[] _head;

        public Reader(MkvSubtitles owner, StreamTicket ticket, byte[] head)
        {
            _owner = owner;
            _ticket = ticket;
            _head = head;
        }

        /// <summary>Reads outside the head (each may cost a request to the source) and the time they took, for the log.</summary>
        public List<string> Reads { get; } = [];

        private async Task<byte[]> ReadAsync(long at, int length, CancellationToken ct)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            byte[] b = await _owner._cache.ReadAsync(_ticket, at, length, ct).ConfigureAwait(false);
            Reads.Add(string.Create(CultureInfo.InvariantCulture, $"{at / 1048576.0:0.#} MB {clock.Elapsed.TotalSeconds:0.0} s"));
            return b;
        }

        public async Task<(uint Id, long Data, long Size)?> HeaderAsync(long at, CancellationToken ct)
        {
            byte[] b;
            int offset;
            if (at + 12 <= _head.Length)
            {
                b = _head;
                offset = (int)at;
            }
            else
            {
                b = await ReadAsync(at, 16, ct).ConfigureAwait(false);
                offset = 0;
            }

            return Ebml.Header(b, offset, b.Length, out uint id, out long size, out int hl) ? (id, at + hl, size) : null;
        }

        /// <summary>The body of the element at <paramref name="at"/>, if it is a <paramref name="id"/>.</summary>
        public async Task<byte[]?> ElementAsync(long at, uint id, int max, CancellationToken ct)
        {
            var h = await HeaderAsync(at, ct).ConfigureAwait(false);
            if (h == null || h.Value.Id != id || h.Value.Size < 0 || h.Value.Size > max)
            {
                return null;
            }

            long data = h.Value.Data, size = h.Value.Size;
            if (data + size <= _head.Length)
            {
                return _head[(int)data..(int)(data + size)];
            }

            byte[] body = await ReadAsync(data, (int)size, ct).ConfigureAwait(false);
            return body.Length == size ? body : null;
        }
    }
}

/// <summary>A subtitle track of a Matroska file and what's been read of it.</summary>
public sealed class SubTrack
{
    private long _pictureBytes;

    public ulong Number { get; init; }

    public required string Codec { get; init; }

    /// <summary>"ass", "srt", "vtt" or "pgs"; null for other picture subtitles (DVD, DVB).</summary>
    public string? Kind { get; init; }

    /// <summary>The bytes of the PGS display sets held in <see cref="Lines"/>.</summary>
    internal long PictureBytes => Interlocked.Read(ref _pictureBytes);

    internal void AddPictureBytes(long count) => Interlocked.Add(ref _pictureBytes, count);

    /// <summary>The ASS script's header (script info and styles).</summary>
    public string? Header { get; init; }

    public string Language { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public int CompAlgo { get; init; } = -1;

    public byte[]? CompSettings { get; init; }

    public bool Encrypted { get; init; }

    internal double MsPerTick { get; set; } = 1;

    internal List<Cue> Cues { get; set; } = [];

    /// <summary>By the block's place in the file; null for a block that couldn't be used.</summary>
    internal ConcurrentDictionary<long, SubLine?> Lines { get; } = new();

    /// <summary>Whether the lines kept on disk have been taken (see <see cref="SubtitleStore"/>).</summary>
    internal bool SavedLoaded { get; set; }

    /// <summary>Whether the index says how long lines last, so those still showing at some point can be found.</summary>
    public bool Spans => Cues.Count > 0 && Cues.Count(c => c.DurationMs >= 0) >= Cues.Count * 0.9;

    public long LastMs => Cues.Count > 0 ? Cues[^1].TimeMs + Math.Max(0, Cues[^1].DurationMs) : 0;

    public int Count => Cues.Count;
}

/// <summary>
/// A line as Matroska stores it: for ASS "ReadOrder,Layer,Style,Name,MarginL,MarginR,MarginV,Effect,Text". For
/// PGS the block's segments (PCS, WDS, PDS, ODS, END) are <paramref name="Data"/> and the text is empty.
/// </summary>
public sealed record SubLine(long StartMs, long DurationMs, string Text, byte[]? Data = null);

/// <summary>Where the index says a subtitle block is.</summary>
internal readonly record struct Cue(long TimeMs, long Cluster, long Rel, long DurationMs)
{
    public long Key => Cluster + Math.Max(0, Rel);
}

internal sealed class MkvFile
{
    public long SegmentStart { get; set; }

    public double MsPerTick { get; set; } = 1;

    /// <summary>What the video's lines are kept under on disk; null when they aren't.</summary>
    public string? StoreKey { get; init; }

    public List<SubTrack> Subtitles { get; } = [];

    public long AttachmentsAt { get; set; } = -1;

    public long AttachmentsSize { get; set; }

    /// <summary>Where the SeekHead says the attachments element starts (its header), when it wasn't walked past.</summary>
    public long AttachmentsSeek { get; set; } = -1;

    public bool HasAttachments => AttachmentsAt > 0 || AttachmentsSeek > 0;

    /// <summary>For the log: how long the start of the file took, and the reads after it.</summary>
    public double HeadSeconds { get; init; }

    public string OpenReads { get; set; } = string.Empty;

    /// <summary>Reads at once beside the video, so the source doesn't slow the picture down.</summary>
    public SemaphoreSlim Reads { get; } = new(6, 6);

    /// <summary>Reads at once for lines far from the playhead.</summary>
    public SemaphoreSlim BackgroundReads { get; } = new(2, 2);

    /// <summary>The header length of each cluster read so far, by its place in the file.</summary>
    public ConcurrentDictionary<long, int> ClusterHeads { get; } = new();

    public Task<FontSet?>? Fonts { get; set; }
}

public sealed class FontSet
{
    public List<byte[]> Data { get; } = [];

    public List<string> Hashes { get; } = [];

    public List<FontFace> Faces { get; } = [];

    private readonly ConcurrentDictionary<int, byte[]> _gzipped = new();

    /// <summary>Adds a font file, unless it's there already, and gives its number.</summary>
    public int Add(byte[] data)
    {
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
        int at = Find(hash);
        if (at < 0)
        {
            at = Data.Count;
            Data.Add(data);
            Hashes.Add(hash);
        }

        return at;
    }

    /// <summary>The number of the font file with this hash, or -1.</summary>
    public int Find(string hash) => Hashes.IndexOf(hash);

    /// <summary>A font file as it's sent: TrueType outlines get about half as large with gzip, others not always smaller.</summary>
    public (byte[] Data, bool Gzip) Sent(int file, bool gzip)
    {
        byte[] data = Data[file];
        if (!gzip)
        {
            return (data, false);
        }

        byte[] zipped = _gzipped.GetOrAdd(file, _ =>
        {
            using var to = new MemoryStream(data.Length / 2);
            using (var zip = new GZipStream(to, CompressionLevel.Optimal, leaveOpen: true))
            {
                zip.Write(data);
            }

            return to.Length < data.Length * 0.95 ? to.ToArray() : data;
        });
        return (zipped, zipped != data);
    }
}

/// <summary>A face of attached font file <paramref name="File"/>, by the names libass may ask for.</summary>
public sealed record FontFace(int File, string Family, IReadOnlyList<string> Names, int Weight, bool Italic);

/// <summary>Minimal EBML reading over a byte array.</summary>
internal static class Ebml
{
    public static bool Id(byte[] b, int pos, int end, out uint id, out int length)
    {
        id = 0;
        length = 0;
        if (pos < 0 || pos >= end)
        {
            return false;
        }

        byte first = b[pos];
        length = first >= 0x80 ? 1 : first >= 0x40 ? 2 : first >= 0x20 ? 3 : first >= 0x10 ? 4 : 0;
        if (length == 0 || pos + length > end)
        {
            return false;
        }

        for (int i = 0; i < length; i++)
        {
            id = (id << 8) | b[pos + i];
        }

        return true;
    }

    /// <summary>A variable-size integer (element sizes, block track numbers). All ones means unknown (-1).</summary>
    public static bool Vint(byte[] b, int pos, int end, out long value, out int length)
    {
        value = 0;
        length = 0;
        if (pos < 0 || pos >= end)
        {
            return false;
        }

        byte first = b[pos];
        int mask = 0x80;
        length = 1;
        while (length <= 8 && (first & mask) == 0)
        {
            length++;
            mask >>= 1;
        }

        if (length > 8 || pos + length > end)
        {
            return false;
        }

        value = first & (mask - 1);
        bool ones = value == mask - 1;
        for (int i = 1; i < length; i++)
        {
            value = (value << 8) | b[pos + i];
            ones &= b[pos + i] == 0xFF;
        }

        if (ones)
        {
            value = -1;
        }

        return true;
    }

    public static bool Header(byte[] b, int pos, int end, out uint id, out long size, out int length)
    {
        size = 0;
        length = 0;
        if (!Id(b, pos, end, out id, out int il) || !Vint(b, pos + il, end, out size, out int sl))
        {
            return false;
        }

        length = il + sl;
        return true;
    }

    public static IEnumerable<(uint Id, int Data, int End)> Children(byte[] b, int start, int end)
    {
        int pos = start;
        end = Math.Min(end, b.Length);
        while (pos < end)
        {
            if (!Header(b, pos, end, out uint id, out long size, out int hl))
            {
                yield break;
            }

            int data = pos + hl;
            if (size < 0 || data + size > end)
            {
                yield return (id, data, end);
                yield break;
            }

            yield return (id, data, (int)(data + size));
            pos = (int)(data + size);
        }
    }

    public static ulong UInt(byte[] b, int start, int end)
    {
        ulong v = 0;
        for (int i = start; i < end && i - start < 8; i++)
        {
            v = (v << 8) | b[i];
        }

        return v;
    }

    public static string Str(byte[] b, int start, int end) => Encoding.UTF8.GetString(b, start, end - start).TrimEnd('\0');
}

/// <summary>The names a font file answers to, from its name table.</summary>
internal static class FontNames
{
    public sealed record Face(string Family, List<string> Names, int Weight, bool Italic);

    public static List<Face> Read(byte[] data)
    {
        var faces = new List<Face>();
        try
        {
            if (data.Length >= 12 && data[0] == 't' && data[1] == 't' && data[2] == 'c' && data[3] == 'f')
            {
                int count = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8)), 64);
                for (int i = 0; i < count; i++)
                {
                    int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12 + (4 * i)));
                    if (ReadFace(data, offset) is Face face)
                    {
                        faces.Add(face);
                    }
                }
            }
            else if (ReadFace(data, 0) is Face face)
            {
                faces.Add(face);
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // A damaged font: whatever was read is kept.
        }

        return faces;
    }

    private static Face? ReadFace(byte[] d, int at)
    {
        int tables = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(at + 4));
        int nameAt = -1, os2At = -1;
        for (int i = 0; i < tables; i++)
        {
            int rec = at + 12 + (16 * i);
            string tag = Encoding.ASCII.GetString(d, rec, 4);
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(rec + 8));
            if (tag == "name")
            {
                nameAt = offset;
            }
            else if (tag == "OS/2")
            {
                os2At = offset;
            }
        }

        if (nameAt < 0)
        {
            return null;
        }

        int weight = 400;
        bool italic = false;
        if (os2At >= 0 && os2At + 64 <= d.Length)
        {
            weight = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(os2At + 4));
            italic = (BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(os2At + 62)) & 1) != 0;
        }

        int count = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(nameAt + 2));
        int strings = nameAt + BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(nameAt + 4));
        var names = new List<string>();
        string? family = null, typoFamily = null;
        for (int i = 0; i < count; i++)
        {
            int rec = nameAt + 6 + (12 * i);
            int platform = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(rec));
            int nameId = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(rec + 6));
            int length = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(rec + 8));
            int offset = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(rec + 10));
            if (nameId is not (1 or 4 or 6 or 16) || strings + offset + length > d.Length)
            {
                continue;
            }

            string value = platform is 0 or 3
                ? Encoding.BigEndianUnicode.GetString(d, strings + offset, length)
                : platform == 1 ? Encoding.Latin1.GetString(d, strings + offset, length) : string.Empty;
            value = value.Trim().TrimEnd('\0');
            if (value.Length == 0)
            {
                continue;
            }

            if (nameId == 1 && (family == null || platform == 3))
            {
                family = value;
            }
            else if (nameId == 16 && (typoFamily == null || platform == 3))
            {
                typoFamily = value;
            }

            string key = value.ToLowerInvariant();
            if (!names.Contains(key))
            {
                names.Add(key);
            }
        }

        family ??= typoFamily;
        return family == null ? null : new Face(family.ToLowerInvariant(), names, weight, italic);
    }
}
