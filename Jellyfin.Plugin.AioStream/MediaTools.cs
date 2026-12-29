using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AioStream;

public interface IFfmpegPaths
{
    string? Ffmpeg { get; }

    string? Ffprobe { get; }
}

/// <summary>Jellyfin's own ffmpeg (jellyfin-ffmpeg), as set in Dashboard > Playback.</summary>
public sealed class JellyfinFfmpegPaths : IFfmpegPaths
{
    private readonly IMediaEncoder _encoder;

    public JellyfinFfmpegPaths(IMediaEncoder encoder)
    {
        _encoder = encoder;
    }

    public string? Ffmpeg => string.IsNullOrEmpty(_encoder.EncoderPath) ? null : _encoder.EncoderPath;

    public string? Ffprobe
    {
        get
        {
            if (!string.IsNullOrEmpty(_encoder.ProbePath))
            {
                return _encoder.ProbePath;
            }

            string? ffmpeg = Ffmpeg;
            if (ffmpeg == null)
            {
                return null;
            }

            string name = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
            string candidate = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? string.Empty, name);
            return File.Exists(candidate) ? candidate : null;
        }
    }
}

/// <summary>Runs ffprobe / ffmpeg on stream links and pipes the result to the browser.</summary>
public sealed class MediaTools
{
    /// <summary>Network input only: a playlist must not be able to make ffmpeg read local files.</summary>
    private const string Protocols = "http,https,tcp,tls,crypto,httpproxy";

    private static readonly HttpClient SubtitleHttp = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(15),
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private static readonly Regex SrtTime = new(@"(\d{1,2}:\d{2}:\d{2}),(\d{3})", RegexOptions.CultureInvariant);

    private static readonly HashSet<string> TextSubtitleCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "subrip", "srt", "ass", "ssa", "webvtt", "mov_text", "text", "microdvd", "subviewer", "jacosub", "realtext", "sami", "stl", "vplayer", "mpl2", "pjs",
    };

    private readonly IFfmpegPaths _paths;
    private readonly IServerSettings _server;
    private readonly SourceCache _cache;
    private readonly ILogger<MediaTools> _log;

    /// <summary>Until when hardware encoding is skipped after it failed to start.</summary>
    private static DateTime _hardwareOffUntil;

    /// <summary>Where every server's temporary files go, each in a folder of its own (see <see cref="SubtitleDir"/>).</summary>
    private static readonly string TempRoot = Path.Combine(Path.GetTempPath(), "jellyfin-aiostream");

    /// <summary>
    /// This server's temporary files: text subtitles written by running remuxes (read back by
    /// <see cref="TailSubtitleAsync"/>) and HLS segments. A folder per server, so that a second server sharing the
    /// temp folder (two on one machine, or containers sharing /tmp) doesn't delete the files of streams this one plays.
    /// </summary>
    private static readonly string SubtitleDir = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));

    /// <summary>Held open (exclusively) while this server runs: a folder whose lock can be taken belongs to no one.</summary>
    private static FileStream? s_ownerLock;

    private static readonly object s_tempLock = new();

    /// <summary>Folders and files from before folders had owners: left alone while this recent (an older version may use them).</summary>
    private static readonly TimeSpan LegacyTempAge = TimeSpan.FromHours(6);

    /// <summary>The running remux of each player page; a page plays one thing at a time.</summary>
    private readonly ConcurrentDictionary<string, PlaybackSession> _sessions = new();
    private readonly Conversions _conversions;

    /// <summary>The running stand-alone subtitle extraction of each player page.</summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _extractions = new();

    /// <summary>
    /// The newest start (remux or HLS) each player page has asked for, by the number it sends with it (g). Starts can
    /// arrive out of order (a quick seek, or a source switch while one is starting); an older one must not replace a newer.
    /// </summary>
    private readonly Dictionary<string, long> _generations = new(StringComparer.Ordinal);

    /// <summary>
    /// Makes <paramref name="session"/> the player's current session, replacing (stopping) its previous one, unless the
    /// player has since asked for a newer start. False when this start is outdated.
    /// </summary>
    private bool TakeOver(string player, long? generation, PlaybackSession session)
    {
        lock (_generations)
        {
            if (generation is long g && g > 0)
            {
                if (_generations.TryGetValue(player, out long newest) && g < newest)
                {
                    return false;
                }

                if (_generations.Count > 2000)
                {
                    _generations.Clear();
                }

                _generations[player] = g;
            }

            CancelPrevious(_sessions, player, session);
            return true;
        }
    }

    /// <summary>Whether a start numbered <paramref name="generation"/> is older than one the player has already made.</summary>
    public bool IsOutdated(string? player, long? generation)
    {
        if (player == null || generation is not long g || g <= 0)
        {
            return false;
        }

        lock (_generations)
        {
            return _generations.TryGetValue(player, out long newest) && g < newest;
        }
    }

    /// <summary>
    /// Points the session's subtitle files at what attempt number <paramref name="attempt"/> writes: all of them when it
    /// writes subtitles, none when it doesn't (readers then extract on their own). <paramref name="all"/> stays complete
    /// for the clean-up.
    /// </summary>
    private static void UseSubtitleFiles(PlaybackSession? session, Dictionary<int, string> all, bool subs)
    {
        if (session == null)
        {
            return;
        }

        session.SubtitleFiles.Clear();
        if (subs)
        {
            foreach (var kv in all)
            {
                session.SubtitleFiles[kv.Key] = kv.Value;
            }
        }
    }

    public MediaTools(IFfmpegPaths paths, IServerSettings server, SourceCache cache, Conversions conversions, ILogger<MediaTools> log)
    {
        _conversions = conversions;
        _paths = paths;
        _server = server;
        _cache = cache;
        _log = log;
        s_log = log;
        ClaimTempDir();
    }

    /// <summary>
    /// Creates this server's temporary folder (held by a lock file) and deletes what servers that have stopped left
    /// behind. Folders of servers still running keep their lock, and are skipped.
    /// </summary>
    private static void ClaimTempDir()
    {
        lock (s_tempLock)
        {
            if (s_ownerLock != null)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(SubtitleDir);
                s_ownerLock = new FileStream(Path.Combine(SubtitleDir, ".owner"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }

            DateTime legacyCutoff = DateTime.UtcNow - LegacyTempAge;
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(TempRoot).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }

            foreach (string path in entries)
            {
                if (string.Equals(path, SubtitleDir, StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    if (!Directory.Exists(path))
                    {
                        // A file of the old layout (all servers' subtitles in one folder).
                        if (File.GetLastWriteTimeUtc(path) < legacyCutoff)
                        {
                            File.Delete(path);
                        }

                        continue;
                    }

                    string owner = Path.Combine(path, ".owner");
                    if (File.Exists(owner))
                    {
                        // Taken only if its server has stopped; a running one holds it.
                        using (new FileStream(owner, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        {
                        }
                    }
                    else if (Directory.GetLastWriteTimeUtc(path) >= legacyCutoff)
                    {
                        // An old layout's HLS folder that may still be playing, or a folder whose lock isn't written yet.
                        continue;
                    }

                    Directory.Delete(path, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use by a running server.
                }
            }
        }
    }

    public bool HasFfmpeg => _paths.Ffmpeg != null;

    public bool HasFfprobe => _paths.Ffprobe != null;

    /// <summary>Container, duration and tracks, in the shape the page uses.</summary>
    public async Task<string?> ProbeAsync(StreamTicket ticket, CancellationToken ct)
    {
        if (ticket.Probe != null)
        {
            return ticket.Probe;
        }

        string? ffprobe = _paths.Ffprobe;
        if (ffprobe == null)
        {
            return null;
        }

        await ticket.ProbeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ticket.Probe != null)
            {
                return ticket.Probe;
            }

            _cache.WarmTail(ticket);

            // MKV and MP4 describe their tracks up front: a few seconds of packets is enough, and every second
            // more is megabytes from a debrid server before the page can list tracks.
            var args = new List<string> { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", "-show_chapters", "-probesize", "20000000", "-analyzeduration", "3000000" };
            AddInput(args, _cache.LocalUrl(ticket), null);
            (int code, string stdout, string stderr) = await RunAsync(ffprobe, args, TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
            if (code != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                // A dead or expired link is reported as such rather than as a probe failure.
                if (_cache.ErrorFor(ticket) is string error)
                {
                    throw new HttpRequestException(error);
                }

                _log.LogWarning("AIO Stream: ffprobe failed ({Code}): {Error}", code, Tail(stderr));
                return null;
            }

            ticket.Probe = Normalise(JsonNode.Parse(stdout) as JsonObject)?.ToJsonString();
            return ticket.Probe;
        }
        finally
        {
            ticket.ProbeLock.Release();
        }
    }

    /// <summary>
    /// The video keyframe at or after <paramref name="seconds"/>. Repackaging copies the video, so it
    /// can only start on a keyframe; seeking there exactly keeps the page's clock (and subtitles) right.
    /// </summary>
    public async Task<double> KeyframeAsync(StreamTicket ticket, double seconds, CancellationToken ct)
    {
        string? ffprobe = _paths.Ffprobe;
        if (ffprobe == null || seconds <= 0)
        {
            return Math.Max(0, seconds);
        }

        string url = _cache.LocalUrl(ticket);
        var args = new List<string>
        {
            "-v", "error", "-select_streams", "v:0", "-skip_frame", "nokey", "-show_entries", "frame=pts_time,best_effort_timestamp_time",
            "-of", "json", "-read_intervals", seconds.ToString("0.###", CultureInfo.InvariantCulture) + "%+#1",
        };
        AddInput(args, url, null);
        (int code, string stdout, _) = await RunAsync(ffprobe, args, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        if (code == 0 && JsonNode.Parse(stdout) is JsonObject root && root["frames"] is JsonArray frames && frames.Count > 0)
        {
            string? t = frames[0]?["pts_time"]?.GetValue<string>() ?? frames[0]?["best_effort_timestamp_time"]?.GetValue<string>();
            if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double k) && k >= 0 && Math.Abs(k - seconds) < 30)
            {
                return k;
            }
        }

        return seconds;
    }

    /// <summary>
    /// Pipes the stream to the browser as fragmented MP4: video copied (or converted to H.264 when
    /// <paramref name="transcodeVideo"/>), the chosen audio track as stereo AAC. The output's time 0
    /// is source time <paramref name="start"/>, which for copied video must be a keyframe
    /// (<see cref="KeyframeAsync"/>): the page adds <paramref name="start"/> back to show the real time.
    /// </summary>
    /// <summary>
    /// Video copied (or converted) and audio as AAC, as fragmented MP4 from <paramref name="start"/>. With a
    /// player id, a remux replaces that page's previous one, and the same ffmpeg writes the file's text
    /// subtitles to temporary files, so the file is downloaded once and only as fast as it's watched.
    /// </summary>
    public async Task RemuxAsync(StreamTicket ticket, HttpResponse response, double start, int audio, bool transcodeVideo, string? player, long maxBitrate, int quality, long? generation, CancellationToken ct)
    {
        string ffmpeg = _paths.Ffmpeg ?? throw new InvalidOperationException("Jellyfin's ffmpeg wasn't found.");
        using Conversions.Slot? slot = transcodeVideo ? TakeSlot(player) : null;
        PlaybackSession? session = string.IsNullOrEmpty(player) ? null : new PlaybackSession(ticket.Id, start, CancellationTokenSource.CreateLinkedTokenSource(ct));
        if (session != null && !TakeOver(player!, generation, session))
        {
            // The page has started something newer since: this one would stop it.
            session.Dispose();
            response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        NoBuffering(response, "video/mp4");
        response.Headers["Accept-Ranges"] = "none";
        CancellationToken token = session?.Token ?? ct;
        List<string> subtitleArgs = session == null ? [] : SubtitleArgs(ticket, session);
        var subtitleFiles = new Dictionary<int, string>(session?.SubtitleFiles ?? new ConcurrentDictionary<int, string>());

        try
        {
            var attempts = Attempts(transcodeVideo, subtitleArgs.Count > 0);
            for (int i = 0; i < attempts.Count && !token.IsCancellationRequested; i++)
            {
                (HardwareChoice? hw, bool subs) = attempts[i];
                if (i > 0)
                {
                    response.StatusCode = StatusCodes.Status200OK;
                    UseSubtitleFiles(session, subtitleFiles, subs);
                }

                List<string> args = RemuxArgs(ticket, start, audio, transcodeVideo, maxBitrate, quality, hw, hls: false, out string kind);
                if (await PipeAsync(ffmpeg, subs ? [.. args, .. subtitleArgs] : args, response, kind, ticket, start, token, sent: slot == null ? null : slot.Touch).ConfigureAwait(false))
                {
                    return;
                }

                if (token.IsCancellationRequested)
                {
                    return;
                }

                AttemptFailed(attempts, i);
            }
        }
        finally
        {
            if (session != null)
            {
                session.Done = true;
                _sessions.TryRemove(new KeyValuePair<string, PlaybackSession>(player!, session));
                session.Dispose();
                _ = DeleteLaterAsync(subtitleFiles.Values.ToList());
            }
        }
    }

    /// <summary>Whether <paramref name="player"/> would have to wait for a conversion.</summary>
    public bool IsBusy(string? player) => _conversions.IsFull(player, Plugin.Settings.MaxConversions);

    /// <exception cref="ConversionsFullException">There are too many already.</exception>
    private Conversions.Slot TakeSlot(string? player)
    {
        Conversions.Slot? slot = _conversions.Take(player, Plugin.Settings.MaxConversions);
        if (slot == null)
        {
            _log.LogInformation("AIO Stream: a viewer has to wait: converting for {Count} already, the most allowed", _conversions.Active);
            throw new ConversionsFullException();
        }

        return slot;
    }

    /// <summary>An HLS stream that has had no request for this long is stopped and its segments deleted.</summary>
    private static readonly TimeSpan HlsIdleLimit = TimeSpan.FromMinutes(10);

    /// <summary>The running HLS streams, by id.</summary>
    private readonly ConcurrentDictionary<string, PlaybackSession> _hls = new();

    /// <summary>A running HLS stream, by the id <see cref="StartHlsAsync"/> gave out.</summary>
    public HlsStream? Hls(string id) => _hls.TryGetValue(id, out PlaybackSession? s) ? s.Hls : null;

    /// <summary>Stops an HLS stream (the page moved on or closed the player).</summary>
    public void StopHls(string id)
    {
        if (_hls.TryGetValue(id, out PlaybackSession? s))
        {
            s.Cancel();
        }
    }

    /// <summary>
    /// Like <see cref="RemuxAsync"/>, as HLS for Apple's players (see <see cref="HlsStream"/>). ffmpeg runs in the
    /// background, not as part of this request: the player fetches the segments separately. Returns the stream's
    /// id once it has enough segments to play, or null when ffmpeg couldn't make any. It replaces the page's previous
    /// stream, whose subtitle requests then follow this one (<see cref="WaitForSessionAsync"/>).
    /// </summary>
    /// <param name="next">
    /// Not to play yet: the next episode, while this one ends. Kept beside the page's stream until the page asks for the
    /// same without this, which then gets it (<see cref="TakeNext"/>).
    /// </param>
    /// <remarks>Throws <see cref="StaleStartException"/> when the page has asked for a newer start meanwhile.</remarks>
    public async Task<string?> StartHlsAsync(StreamTicket ticket, double start, int audio, bool transcodeVideo, string player, long maxBitrate, int quality, long? generation, bool next, CancellationToken ct)
    {
        string ffmpeg = _paths.Ffmpeg ?? throw new InvalidOperationException("Jellyfin's ffmpeg wasn't found.");
        var wanted = new StreamWanted(ticket.Id, Math.Round(start, 3), audio, transcodeVideo, maxBitrate, quality);
        if (!next && TakeNext(player, generation, wanted) is PlaybackSession made)
        {
            return await ReadyAsync(made, ct).ConfigureAwait(false);
        }

        Conversions.Slot? slot = !transcodeVideo ? null
            : next ? _conversions.TakeNext(player, Plugin.Settings.MaxConversions) ?? throw new ConversionsFullException()
            : TakeSlot(player);
        var session = new PlaybackSession(ticket.Id, start, new CancellationTokenSource()) { Wanted = wanted, Slot = slot };
        if (!TakeOver(next ? player + NextSuffix : player, generation, session))
        {
            slot?.Dispose();
            session.Dispose();
            throw new StaleStartException();
        }

        JsonNode? video = ticket.Probe == null ? null : JsonNode.Parse(ticket.Probe)?["video"];
        bool ts = HlsAsTs(video?["codec"]?.ToString(), transcodeVideo);
        string? range = ts ? null : video?["range"]?.ToString();
        var hls = new HlsStream(Path.Combine(SubtitleDir, "hls-" + session.Id), ts, range, video?["frameRate"]?.GetValue<double>() ?? 0);
        session.Hls = hls;
        hls.Made = slot == null ? null : slot.Touch;
        List<string> subtitleArgs = SubtitleArgs(ticket, session);
        _hls[session.Id] = session;
        _ = Task.Run(() => RunHlsAsync(ffmpeg, session, player, ticket, start, audio, transcodeVideo, maxBitrate, quality, subtitleArgs, slot));
        return await ReadyAsync(session, ct).ConfigureAwait(false);
    }

    /// <summary>Added to a player's id for the stream of its next episode. (Not a character an id can have.)</summary>
    private const string NextSuffix = "+next";

    /// <summary>
    /// The stream made ahead for <paramref name="player"/>, if it's exactly what the page wants to play now: from here on
    /// it's the page's stream, in place of the last one.
    /// </summary>
    private PlaybackSession? TakeNext(string player, long? generation, StreamWanted wanted)
    {
        if (!_sessions.TryGetValue(player + NextSuffix, out PlaybackSession? session)
            || session.Wanted != wanted
            || session.Token.IsCancellationRequested
            || session.Hls is not HlsStream hls
            || hls.Ready is { IsCompletedSuccessfully: true, Result: false }
            || session.Slot?.Watch(Plugin.Settings.MaxConversions) == false)
        {
            return null;
        }

        if (!TakeOver(player, generation, session))
        {
            throw new StaleStartException();
        }

        _sessions.TryRemove(new KeyValuePair<string, PlaybackSession>(player + NextSuffix, session));
        _log.LogInformation("AIO Stream: HLS {Id}, made ahead, is played now", session.Id[..6]);
        return session;
    }

    /// <summary>The stream's id once it can be played; null when ffmpeg couldn't make it.</summary>
    private static async Task<string?> ReadyAsync(PlaybackSession session, CancellationToken ct)
    {
        Task<bool> ready = session.Hls!.Ready;
        object mine = session.WaitedForBy = new object();
        try
        {
            return await ready.WaitAsync(ct).ConfigureAwait(false) ? session.Id : null;
        }
        catch (OperationCanceledException)
        {
            // The page gave up waiting: nobody will play it. (Unless it was made ahead, and another request waits for it now.)
            if (session.WaitedForBy == mine)
            {
                session.Cancel();
            }

            throw;
        }
    }

    private async Task RunHlsAsync(string ffmpeg, PlaybackSession session, string player, StreamTicket ticket, double start, int audio, bool transcodeVideo, long maxBitrate, int quality, List<string> subtitleArgs, Conversions.Slot? slot)
    {
        HlsStream hls = session.Hls!;
        CancellationToken token = session.Token;
        var subtitleFiles = new Dictionary<int, string>(session.SubtitleFiles);
        try
        {
            var attempts = Attempts(transcodeVideo, subtitleArgs.Count > 0);
            int made = 0;
            bool complete = false;
            for (int i = 0; i < attempts.Count && !token.IsCancellationRequested; i++)
            {
                (HardwareChoice? hw, bool subs) = attempts[i];
                if (i > 0)
                {
                    UseSubtitleFiles(session, subtitleFiles, subs);
                }

                List<string> args = RemuxArgs(ticket, start, audio, transcodeVideo, maxBitrate, quality, hw, hls: true, out string kind);
                (made, complete) = await SegmentAsync(ffmpeg, subs ? [.. args, .. subtitleArgs] : args, hls, kind, ticket, start, token).ConfigureAwait(false);
                if (made > 0 || token.IsCancellationRequested)
                {
                    break;
                }

                hls.Reset();
                AttemptFailed(attempts, i);
            }

            // Only a stream that reached the end of the file ends its playlist: players take #EXT-X-ENDLIST as the end of
            // the video, and the page would count the episode as watched.
            hls.Finish(made > 0 && complete && !token.IsCancellationRequested && hls.Idle < HlsIdleLimit);
            session.Done = true;
            slot?.Dispose(); // converted: it's only watched from here on

            if (made > 0 && !complete && !token.IsCancellationRequested)
            {
                // ffmpeg stopped part way (it failed, or the source did). The segments made still play; once the player
                // has asked for the last of them the stream goes away, and the page, finding it gone when the player
                // runs dry, starts a new one from there (checkHls).
                _log.LogWarning("AIO Stream: HLS stream of {File} stopped before the end of the file; the page will continue from there", ticket.Filename ?? "stream");
                while (!token.IsCancellationRequested && hls.Idle < HlsIdleLimit && !hls.PlayerReachedEnd)
                {
                    await Task.Delay(1000, token).ConfigureAwait(false);
                }

                await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                return;
            }

            // Kept for seeking back and for a player still reading, until it goes quiet or the page moves on.
            while (!token.IsCancellationRequested && hls.Idle < HlsIdleLimit)
            {
                await Task.Delay(5000, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "AIO Stream: HLS stream of {File} failed", ticket.Filename ?? "stream");
        }
        finally
        {
            slot?.Dispose();
            session.Done = true;
            _hls.TryRemove(session.Id, out _);
            _sessions.TryRemove(new KeyValuePair<string, PlaybackSession>(player, session));
            _sessions.TryRemove(new KeyValuePair<string, PlaybackSession>(player + NextSuffix, session));
            hls.Dispose();
            session.Dispose();
            _ = DeleteLaterAsync(subtitleFiles.Values.ToList());
        }
    }

    /// <summary>
    /// Runs ffmpeg and cuts its output into the HLS stream's segments. Returns how many it made, and whether they
    /// reach the end of the file: ffmpeg ended without an error and, when the file's length is known, the segments
    /// cover it (ffmpeg also ends "well" when the source stops sending for good).
    /// </summary>
    private async Task<(int Made, bool Complete)> SegmentAsync(string exe, List<string> args, HlsStream hls, string kind, StreamTicket ticket, double start, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        string name = ticket.Filename ?? "stream";
        string id = Path.GetFileName(hls.Folder).Replace("hls-", string.Empty, StringComparison.Ordinal);
        _log.LogInformation("AIO Stream: {Kind} (HLS {Id}) started for {File} at {Start:0.#} s", kind, id.Length > 6 ? id[..6] : id, name, start);
        using Process process = Start(exe, args, redirectInput: false);
        var stderr = new StringBuilder();
        Task drain = DrainAsync(process.StandardError, stderr);
        string ending = "finished";
        bool exitedWell = false;
        try
        {
            await hls.SegmentAsync(
                process.StandardOutput.BaseStream,
                HlsIdleLimit,
                () => _log.LogInformation("AIO Stream: {Kind} (HLS) of {File} was ready to play after {Seconds:0.0} s", kind, name, clock.Elapsed.TotalSeconds),
                ct).ConfigureAwait(false);
            try
            {
                await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                exitedWell = process.ExitCode == 0;
            }
            catch (TimeoutException)
            {
            }

            if (!exitedWell)
            {
                ending = "failed (ffmpeg " + (process.HasExited ? "exited with " + process.ExitCode.ToString(CultureInfo.InvariantCulture) : "didn't exit") + ")";
            }
            else if (DurationOf(ticket) is double length && start + hls.MadeSeconds < length - 15)
            {
                exitedWell = false;
                ending = $"stopped early (at {start + hls.MadeSeconds:0} s of {length:0} s: the source stopped sending)";
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            ending = ct.IsCancellationRequested ? "stopped by the page" : "stopped: the player went quiet";
        }
        catch (InvalidDataException ex)
        {
            ending = "failed (" + ex.Message + ")";
        }
        finally
        {
            Kill(process);
            await drain.ConfigureAwait(false);
        }

        // Counted by the stream: one that stopped part way (the player went quiet) still made its segments.
        int made = hls.Count;
        string error = Tail(stderr.ToString());
        _log.LogInformation(
            "AIO Stream: {Kind} (HLS) of {File} {Ending} after {Seconds:0} s, {Segments} segments; {Requests}{Error}",
            kind,
            name,
            ending,
            clock.Elapsed.TotalSeconds,
            made,
            hls.Requests,
            error.Length > 0 ? ": " + error : string.Empty);
        if (made == 0 && !ct.IsCancellationRequested)
        {
            _log.LogWarning("AIO Stream: ffmpeg produced no output for {File}: {Error}", name, error);
        }

        return (made, exitedWell);
    }

    /// <summary>The file's length in seconds from its probe, if known.</summary>
    internal static double? DurationOf(StreamTicket ticket)
    {
        try
        {
            return ticket.Probe != null && JsonNode.Parse(ticket.Probe)?["duration"] is JsonNode d && d.GetValue<double>() is double s && s > 0 ? s : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// ffmpeg's arguments for a remux: video copied (or converted), the chosen audio track (as AAC unless it's
    /// stereo AAC already), as fragmented MP4 on stdout whose time 0 is source time <paramref name="start"/>.
    /// For HLS, MPEG-TS (see <see cref="HlsAsTs"/>), or MP4 fragments that start only at keyframes, so that
    /// segments can be cut between any two of them.
    /// </summary>
    /// <summary>
    /// HLS as MPEG-TS, the format Apple's players handle best, for H.264 (converted video always is); HEVC as
    /// fragmented MP4, the only way they take it.
    /// </summary>
    private static bool HlsAsTs(string? codec, bool transcodeVideo)
        => transcodeVideo || codec is not ("hevc" or "h265");

    private List<string> RemuxArgs(StreamTicket ticket, double start, int audio, bool transcodeVideo, long maxBitrate, int quality, HardwareChoice? hw, bool hls, out string kind)
    {
        JsonObject? probe = ticket.Probe == null ? null : JsonNode.Parse(ticket.Probe) as JsonObject;
        string videoCodec = probe?["video"]?["codec"]?.GetValue<string>() ?? string.Empty;
        JsonNode? audioTrack = (probe?["audio"] as JsonArray)?.FirstOrDefault(a => a?["index"]?.GetValue<int>() == audio);
        string audioCodec = audioTrack?["codec"]?.GetValue<string>() ?? string.Empty;
        int channels = audioTrack?["channels"]?.GetValue<int>() ?? 0;

        // Converted video gets the bitrate limit minus the audio. It also drops to 720p / 480p at low limits, unless
        // the viewer picked a quality: that's the size they get.
        long videoBitrate = maxBitrate > 0 ? Math.Max(400_000, maxBitrate - 192_000) : 0;
        int height;
        if (quality > 0)
        {
            quality = Math.Clamp(quality, 360, Math.Clamp(Plugin.Settings.MaxTranscodeHeight, 360, 2160));
            height = VideoEncoders.FitHeight(quality, probe?["video"]?["width"]?.GetValue<int>() ?? 0, probe?["video"]?["height"]?.GetValue<int>() ?? 0);
        }
        else
        {
            height = VideoEncoders.HeightFor(Plugin.Settings.MaxTranscodeHeight, videoBitrate);
        }

        // ffmpeg seeks ~0.13 s before -ss when a file has B-frames, so seeking exactly onto a keyframe lands
        // on the one before it (often 10 s earlier). Seeking a little past it and keeping the source
        // timestamps (-copyts), shifted by exactly the keyframe time, makes output 0 = that keyframe.
        double seek = start > 0 && !transcodeVideo ? start + 0.25 : start;

        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-copyts" };
        string encoder = "copy";
        List<string>? video = null;
        if (transcodeVideo)
        {
            string? toneMap = VideoEncoders.ToneMap(probe?["video"]?["range"]?.ToString(), _server.HasFilter("tonemapx"), _server.HasFilter("zscale"));
            var built = VideoEncoders.Build(hw, height, videoBitrate, toneMap);
            args.AddRange(built.Global);
            video = built.Output;
            encoder = built.Name;
        }

        AddInput(args, _cache.LocalUrl(ticket), seek);
        args.AddRange(["-map", "0:v:0", "-map", "0:a:" + Math.Max(0, audio).ToString(CultureInfo.InvariantCulture) + "?"]);
        if (video != null)
        {
            args.AddRange(video);
        }
        else
        {
            args.AddRange(["-c:v", "copy"]);
            if (videoCodec is "hevc" or "h265")
            {
                args.AddRange(["-tag:v", "hvc1"]);
            }
        }

        // Copied audio would start at the demuxer's position rather than the seek point, so it's only
        // copied alongside copied video (both start at the keyframe).
        // A browser can accept AAC-LC but reject HE-AAC. Copying HE-AAC would repeat the failure.
        string audioProfile = audioTrack?["profile"]?.ToString() ?? string.Empty;
        if (!transcodeVideo && audioCodec == "aac" && channels is > 0 and <= 2 && audioProfile is "LC" or "")
        {
            args.AddRange(["-c:a", "copy"]);
        }
        else
        {
            args.AddRange(["-c:a", "aac", "-ac", "2", "-b:a", "192k"]);
        }

        args.AddRange([
            "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1", "-max_muxing_queue_size", "2048",
            "-output_ts_offset", (-start).ToString("0.###", CultureInfo.InvariantCulture),
        ]);
        if (hls && HlsAsTs(videoCodec, transcodeVideo))
        {
            args.AddRange(["-f", "mpegts"]);
        }
        else if (hls)
        {
            // As ffmpeg's own HLS muxer writes it, which is what Apple's players are known to take: the movie
            // header after the first fragment, with edit lists for where each track starts, a sidx box before each
            // fragment, and one fragment (from a keyframe, at least a segment long) per segment.
            args.AddRange(["-f", "mp4", "-movflags", "frag_keyframe+dash+delay_moov", "-min_frag_duration", "6000000"]);
        }
        else
        {
            // Browsers playing the stream as it comes get data sooner with short fragments.
            args.AddRange(["-f", "mp4", "-movflags", "frag_keyframe+empty_moov+default_base_moof", "-frag_duration", "2000000"]);
        }

        args.Add("pipe:1");
        kind = transcodeVideo ? $"transcode ({encoder}{(quality > 0 ? $", {quality}p" : string.Empty)}{(videoBitrate > 0 ? ", " + (maxBitrate / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + " Mbps" : string.Empty)})" : "remux";
        return args;
    }

    /// <summary>A second ffmpeg output per text subtitle track, written to the session's temporary files.</summary>
    private static List<string> SubtitleArgs(StreamTicket ticket, PlaybackSession session)
    {
        JsonObject? probe = ticket.Probe == null ? null : JsonNode.Parse(ticket.Probe) as JsonObject;
        var args = new List<string>();
        foreach (JsonNode? sub in (probe?["subs"] as JsonArray ?? []).Take(16))
        {
            if (sub?["text"]?.GetValue<bool>() == true && sub["index"] is JsonNode idx)
            {
                int track = idx.GetValue<int>();
                string path = Path.Combine(SubtitleDir, $"{session.Id}-{track}.vtt");
                session.SubtitleFiles[track] = path;
                args.AddRange(["-map", "0:s:" + track.ToString(CultureInfo.InvariantCulture), "-c:s", "webvtt", "-flush_packets", "1", "-f", "webvtt", path]);
            }
        }

        if (args.Count > 0)
        {
            Directory.CreateDirectory(SubtitleDir);
        }

        return args;
    }

    /// <summary>Ways to run a remux, most capable first; each later one drops what may have made ffmpeg fail to start.</summary>
    private List<(HardwareChoice? Hw, bool Subs)> Attempts(bool transcodeVideo, bool subtitles)
    {
        HardwareChoice? hardware = transcodeVideo && Plugin.Settings.UseHardwareEncoding && DateTime.UtcNow >= _hardwareOffUntil ? _server.Hardware : null;
        var attempts = new List<(HardwareChoice? Hw, bool Subs)>();
        foreach (HardwareChoice? hw in hardware != null ? new[] { hardware, null } : new HardwareChoice?[] { null })
        {
            if (subtitles)
            {
                attempts.Add((hw, true));
            }

            attempts.Add((hw, false));
        }

        return attempts;
    }

    private void AttemptFailed(List<(HardwareChoice? Hw, bool Subs)> attempts, int i)
    {
        (HardwareChoice? hw, bool subs) = attempts[i];
        if (hw != null && (i + 1 >= attempts.Count || attempts[i + 1].Hw == null))
        {
            // The hardware encoder doesn't work here (no device access, driver...): use the CPU for a while.
            _hardwareOffUntil = DateTime.UtcNow.AddMinutes(30);
            _log.LogWarning("AIO Stream: hardware encoding ({Type}) failed; converting on the CPU for the next 30 minutes", hw.Type);
        }
        else if (subs)
        {
            _log.LogInformation("AIO Stream: retrying without subtitle tracks");
        }
    }

    /// <summary>Removes a finished remux's subtitle files once pages reading them have caught up.</summary>
    private static async Task DeleteLaterAsync(List<string> files)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            foreach (string f in files)
            {
                try
                {
                    File.Delete(f);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception)
        {
            // Never let clean-up surface as an unobserved task exception.
        }
    }

    /// <summary>
    /// One text subtitle track as WebVTT from <paramref name="start"/>, for files played directly (a remux
    /// writes its own, see <see cref="TailSubtitleAsync"/>), sent cue by cue as ffmpeg reaches them. Times
    /// stay absolute (-copyts), so the page can merge the cues of several requests. Reading subtitles means reading the whole
    /// file, so the input is held to 1.5x real time after the first minute: unthrottled, ffmpeg would
    /// download a multi-GB file as fast as the connection allows and starve the video. Between cues go
    /// "NOTE read 123.4" blocks saying how far the file has been read, so the page can tell when the
    /// server reads it slower than it plays. A PGS track comes the same way, its display sets as
    /// "NOTE pgs" blocks among the notes (see <see cref="SupCues"/>).
    /// </summary>
    /// <param name="length">Only this many seconds, then the response ends (for proxies that hold back streamed responses).</param>
    public async Task ExtractSubtitleAsync(StreamTicket ticket, HttpResponse response, int track, double start, double? length, string? player, CancellationToken ct)
    {
        string ffmpeg = _paths.Ffmpeg ?? throw new InvalidOperationException("Jellyfin's ffmpeg wasn't found.");
        string url = _cache.LocalUrl(ticket);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!string.IsNullOrEmpty(player))
        {
            CancelPrevious(_extractions, player, cts);
        }

        try
        {
            // -analyzeduration 1 s: the probe already read the start of the file (3 s of it), and ffmpeg's
            // default 5 s goes past that, costing one more wait on the debrid server before the first line.
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-copyts", "-readrate", "1.5", "-readrate_initial_burst", "60", "-analyzeduration", "1000000" };
            AddInput(args, url, start);
            JsonNode? probe = ticket.Probe != null ? JsonNode.Parse(ticket.Probe) : null;
            string map = "0:s:" + Math.Max(0, track).ToString(CultureInfo.InvariantCulture);

            // PGS has no text to convert: its display sets go as they are (a .sup stream), for the page to draw.
            bool pictures = (probe?["subs"] as JsonArray)?.OfType<JsonObject>()
                .FirstOrDefault(x => x["index"]?.GetValue<int>() == track)?["codec"]?.GetValue<string>() == "hdmv_pgs_subtitle";
            args.AddRange(pictures
                ? ["-map", map, "-c:s", "copy", "-flush_packets", "1", "-f", "sup", "pipe:1"]
                : ["-map", map, "-c:s", "webvtt", "-flush_packets", "1", "-f", "webvtt", "pipe:1"]);

            // The audio's packets, one line each on stderr, show how far ffmpeg has read (subtitles are sparse).
            // A piece (length) ends once that passes its end; ffmpeg's own -t/-to don't stop a subtitle
            // stream, so it would read the rest of the file.
            bool hasAudio = probe?["audio"] is JsonArray { Count: > 0 };
            var progress = hasAudio || length is > 0 ? new ReadProgress { StopAt = start + (length ?? double.PositiveInfinity) + 2 } : null;
            if (progress != null)
            {
                args.AddRange(["-map", hasAudio ? "0:a:0" : "0:v:0", "-c", "copy", "-f", "framecrc", "pipe:2"]);
            }

            NoBuffering(response, CueStreamType);
            if (pictures && !response.HasStarted)
            {
                // ffmpeg's WebVTT starts with this; a stretch without pictures then still answers with a body.
                await response.WriteAsync("WEBVTT\n\n", cts.Token).ConfigureAwait(false);
            }

            if (pictures && progress != null)
            {
                // Progress notes may go out before the first picture (only whole blocks are ever sent).
                progress.AtCueBoundary = true;
            }

            await PipeAsync(ffmpeg, args, response, length is > 0 ? "subtitle window" : "subtitle extraction", ticket, start, cts.Token, progress, pictures ? new SupCues() : null).ConfigureAwait(false);
        }
        finally
        {
            if (!string.IsNullOrEmpty(player))
            {
                _extractions.TryRemove(new KeyValuePair<string, CancellationTokenSource>(player, cts));
            }
        }
    }

    /// <summary>The page's running remux of this ticket, started at <paramref name="start"/>, once it exists.</summary>
    public async Task<PlaybackSession?> WaitForSessionAsync(string player, string ticketId, double start, CancellationToken ct)
    {
        for (int i = 0; i < 40; i++)
        {
            if (_sessions.TryGetValue(player, out PlaybackSession? s) && s.TicketId == ticketId && Math.Abs(s.Start - start) < 0.05)
            {
                return s;
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// Streams a subtitle track the remux is writing, following the file as it grows; with
    /// <paramref name="once"/>, sends what it holds so far and ends (the page asks again later).
    /// </summary>
    public async Task TailSubtitleAsync(PlaybackSession session, int track, HttpResponse response, bool once, CancellationToken ct)
    {
        NoBuffering(response, CueStreamType);
        if (!session.SubtitleFiles.TryGetValue(track, out string? path))
        {
            await response.WriteAsync("WEBVTT\n\n", ct).ConfigureAwait(false);
            return;
        }

        FileStream? file = null;
        bool wrote = false, finished = false;
        var pending = new MemoryStream();
        try
        {
            byte[] buffer = new byte[16 * 1024];
            while (!ct.IsCancellationRequested)
            {
                if (file == null)
                {
                    if (File.Exists(path))
                    {
                        file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    }
                    else if (session.Done)
                    {
                        break;
                    }
                    else
                    {
                        await Task.Delay(300, ct).ConfigureAwait(false);
                        continue;
                    }
                }

                int read = await file.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read > 0)
                {
                    pending.Write(buffer, 0, read);
                    continue;
                }

                // Caught up with ffmpeg: send what it wrote. Its WebVTT writer puts the blank line that ends a
                // cue in front of the next cue, so add it here or the page would hold each cue until the next.
                if (pending.Length > 0 && pending.GetBuffer()[pending.Length - 1] == (byte)'\n')
                {
                    pending.WriteByte((byte)'\n');
                    await response.Body.WriteAsync(pending.GetBuffer().AsMemory(0, (int)pending.Length), ct).ConfigureAwait(false);
                    await response.Body.FlushAsync(ct).ConfigureAwait(false);
                    pending.SetLength(0);
                    wrote = true;
                }

                if (finished || once)
                {
                    break;
                }
                else if (session.Done)
                {
                    finished = true; // one more read for whatever was written last
                }
                else
                {
                    await Task.Delay(300, ct).ConfigureAwait(false);
                }
            }

            if (!wrote && !ct.IsCancellationRequested)
            {
                await response.WriteAsync("WEBVTT\n\n", ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The page seeked, switched track or closed.
        }
        finally
        {
            await pending.DisposeAsync().ConfigureAwait(false);
            if (file != null)
            {
                await file.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static void CancelPrevious<T>(ConcurrentDictionary<string, T> map, string key, T replacement)
        where T : class
    {
        T? old = null;
        map.AddOrUpdate(key, replacement, (_, existing) =>
        {
            old = existing;
            return replacement;
        });
        try
        {
            switch (old)
            {
                case CancellationTokenSource c:
                    c.Cancel();
                    break;
                case PlaybackSession p:
                    p.Cancel();
                    break;
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>An addon subtitle file (SRT, VTT, ASS…) as WebVTT.</summary>
    public async Task<string?> ConvertSubtitleAsync(StreamTicket ticket, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ticket.Url);
        TicketStore.AddHeaders(request, ticket.Headers);
        using var reply = await SubtitleHttp.SendAsync(request, ct).ConfigureAwait(false);
        reply.EnsureSuccessStatusCode();
        byte[] bytes = await reply.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length > 20_000_000)
        {
            return null;
        }

        string text = Decode(bytes, reply.Content.Headers.ContentType?.CharSet, ticket.Lang).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string trimmed = text.TrimStart('﻿', ' ', '\n', '\t');
        if (trimmed.StartsWith("WEBVTT", StringComparison.Ordinal))
        {
            return trimmed;
        }

        bool looksSrt = Regex.IsMatch(trimmed, @"^\d+\s*\n\s*\d{1,2}:\d{2}:\d{2}[,.]\d{3}\s*-->", RegexOptions.CultureInvariant)
                        || Regex.IsMatch(trimmed, @"^\d{1,2}:\d{2}:\d{2}[,.]\d{3}\s*-->", RegexOptions.CultureInvariant);
        if (looksSrt || _paths.Ffmpeg == null)
        {
            return "WEBVTT\n\n" + SrtTime.Replace(trimmed, "$1.$2");
        }

        // ASS, MicroDVD and friends: let ffmpeg convert from stdin.
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-i", "pipe:0", "-map", "0:s:0", "-c:s", "webvtt", "-f", "webvtt", "pipe:1" };
        (int code, string vtt, _) = await RunAsync(_paths.Ffmpeg, args, TimeSpan.FromSeconds(30), ct, Encoding.UTF8.GetBytes(text)).ConfigureAwait(false);
        return code == 0 ? vtt : null;
    }

    /// <summary>
    /// Subtitle text from its bytes: a byte order mark first (UTF-8/16/32), then UTF-16 without one, the charset the
    /// server named, UTF-8, and last the usual Windows code page of the subtitle's language (Cyrillic, Arabic, Greek…),
    /// which is what subtitles that aren't Unicode are written in. Western European (1252) when the language says nothing.
    /// </summary>
    internal static string Decode(byte[] bytes, string? charset = null, string? lang = null)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0 && bytes[3] == 0)
        {
            return new UTF32Encoding(false, false).GetString(bytes, 4, bytes.Length - 4);
        }

        if (bytes.Length >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            return new UTF32Encoding(true, false).GetString(bytes, 4, bytes.Length - 4);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        // UTF-16 without a mark: text whose every other byte is zero (subtitles are mostly digits and ASCII punctuation).
        if (bytes.Length >= 64)
        {
            int n = Math.Min(bytes.Length, 4096) & ~1, evenZero = 0, oddZero = 0;
            for (int i = 0; i < n; i += 2)
            {
                evenZero += bytes[i] == 0 ? 1 : 0;
                oddZero += bytes[i + 1] == 0 ? 1 : 0;
            }

            if (oddZero > n / 6 && evenZero < n / 50)
            {
                return Encoding.Unicode.GetString(bytes);
            }

            if (evenZero > n / 6 && oddZero < n / 50)
            {
                return Encoding.BigEndianUnicode.GetString(bytes);
            }
        }

        // A charset the server names, unless it's one servers name by default without knowing (UTF-8, Latin-1).
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                Encoding named = Encoding.GetEncoding(charset.Trim().Trim('"'));
                if (named.CodePage is not (65001 or 28591 or 1252 or 20127))
                {
                    return named.GetString(bytes);
                }
            }
            catch (ArgumentException)
            {
            }
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
        }

        try
        {
            return Encoding.GetEncoding(LegacyCodePage(lang)).GetString(bytes);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    /// <summary>The Windows code page subtitles in a language were usually saved in before Unicode.</summary>
    private static int LegacyCodePage(string? lang)
    {
        string l = (lang ?? string.Empty).Trim().ToLowerInvariant();
        int dash = l.IndexOfAny(['-', '_']);
        if (dash > 0)
        {
            l = l[..dash];
        }

        return l switch
        {
            "ru" or "rus" or "uk" or "ukr" or "be" or "bel" or "bg" or "bul" or "sr" or "srp" or "mk" or "mac" or "mkd" or "kk" or "kaz" => 1251,
            "ar" or "ara" or "fa" or "per" or "fas" or "ur" or "urd" => 1256,
            "el" or "gre" or "ell" => 1253,
            "he" or "heb" or "iw" => 1255,
            "tr" or "tur" or "az" or "aze" => 1254,
            "pl" or "pol" or "cs" or "cze" or "ces" or "sk" or "slo" or "slk" or "hu" or "hun" or "ro" or "rum" or "ron"
                or "hr" or "hrv" or "scr" or "sl" or "slv" or "bs" or "bos" or "sq" or "alb" or "sqi" => 1250,
            "et" or "est" or "lv" or "lav" or "lt" or "lit" => 1257,
            "vi" or "vie" => 1258,
            "th" or "tha" => 874,
            "ja" or "jpn" => 932,
            "zh" or "chi" or "zho" => 936,
            "ko" or "kor" => 949,
            _ => 1252,
        };
    }

    /// <summary>Input options for a stream read through <see cref="SourceCache"/> (which adds the source's headers).</summary>
    private static void AddInput(List<string> args, string url, double? start)
    {
        args.AddRange([
            "-protocol_whitelist", Protocols,
            "-reconnect", "1", "-reconnect_on_network_error", "1", "-reconnect_delay_max", "10",
            "-rw_timeout", "30000000",
        ]);
        if (start is > 0)
        {
            args.AddRange(["-ss", start.Value.ToString("0.###", CultureInfo.InvariantCulture)]);
        }

        args.AddRange(["-i", url]);
    }

    /// <summary>
    /// For responses written bit by bit: no buffering here, and asks reverse proxies not to hold them back
    /// either (nginx reads X-Accel-Buffering; no-transform stops compressing proxies such as Cloudflare
    /// from collecting the text first). Otherwise subtitle cues sit in a proxy buffer for minutes.
    /// </summary>
    /// <summary>
    /// Subtitle cues as the page receives them: WebVTT text, labelled as an event stream because proxies
    /// such as Cloudflare pass those through as they're written, while other text they may collect first.
    /// The page reads the body itself, so the label changes nothing else.
    /// </summary>
    internal const string CueStreamType = "text/event-stream; charset=utf-8";

    internal static void NoBuffering(HttpResponse response, string contentType)
    {
        if (!response.HasStarted)
        {
            // The subtitle endpoint may already have sent these with the WebVTT header.
            response.ContentType = contentType;
            response.Headers.CacheControl = "no-store, no-transform";
            response.Headers["X-Accel-Buffering"] = "no";
        }

        Unbuffer(response);
    }

    private static ILogger? s_log;
    private static int s_unwrapLogged;

    /// <summary>
    /// Sends this response straight to the connection. A server middleware (usually another plugin's, to
    /// edit pages) may swap the response body for an in-memory buffer that it copies out only when the
    /// request ends: a stream then reaches the browser only when it stops, or when the buffer hits its
    /// 2 GB limit, which shows as remuxes taking half a minute or more to start. Plugins' middleware
    /// runs outside Jellyfin's own, so such a buffer usually sits under Jellyfin's response compression
    /// and can't be unwrapped layer by layer. Kestrel's connection is itself the bottom body feature (and
    /// the feature collection), so this takes it from there; the layers above then stay empty.
    /// </summary>
    internal static void Unbuffer(HttpResponse response)
    {
        var features = response.HttpContext.Features;
        var current = features.Get<IHttpResponseBodyFeature>();
        IHttpResponseBodyFeature? bottom = features as IHttpResponseBodyFeature;
        if (bottom == null)
        {
            // Not Kestrel: undo what replaced the body through HttpResponse.Body, as far as that goes.
            bottom = current;
            while (bottom is StreamResponseBodyFeature wrapped && wrapped.PriorFeature != null)
            {
                bottom = wrapped.PriorFeature;
            }
        }

        if (bottom != null && current != null && !ReferenceEquals(bottom, current) && !response.HasStarted)
        {
            features.Set(bottom);
            if (Interlocked.Exchange(ref s_unwrapLogged, 1) == 0)
            {
                s_log?.LogInformation(
                    "AIO Stream: video and subtitle streams go straight to the connection, past {Layers}",
                    Describe(current, bottom));
            }
        }

        bottom?.DisableBuffering();
    }

    /// <summary>The response layers above Kestrel's, for the log: e.g. "ResponseCompressionBody".</summary>
    private static string Describe(IHttpResponseBodyFeature top, IHttpResponseBodyFeature bottom)
    {
        var names = new List<string>();
        IHttpResponseBodyFeature? layer = top;
        while (layer != null && !ReferenceEquals(layer, bottom) && names.Count < 8)
        {
            if (layer is StreamResponseBodyFeature wrapped)
            {
                names.Add(wrapped.Stream.GetType().Name);
                layer = wrapped.PriorFeature;
            }
            else
            {
                names.Add(layer.GetType().Name);
                break;
            }
        }

        return string.Join(" > ", names);
    }

    /// <param name="pictures">Turns ffmpeg's .sup output into text blocks before it is sent.</param>
    private async Task<bool> PipeAsync(string exe, List<string> args, HttpResponse response, string kind, StreamTicket ticket, double start, CancellationToken ct, ReadProgress? progress = null, SupCues? pictures = null, Action? sent = null)
    {
        Unbuffer(response);
        var clock = Stopwatch.StartNew();
        string name = ticket.Filename ?? "stream";
        _log.LogInformation("AIO Stream: {Kind} started for {File} at {Start:0.#} s", kind, name, start);
        using Process process = Start(exe, args, redirectInput: false);
        var stderr = new StringBuilder();
        Task drain = DrainAsync(process.StandardError, stderr, progress == null ? null : async line =>
        {
            bool handled = await progress.OnLineAsync(line, response, ct).ConfigureAwait(false);
            if (progress.Past)
            {
                // Read past the end of the piece asked for: stop ffmpeg. What it wrote still drains below.
                Kill(process);
            }

            return handled;
        });
        bool wrote = false, rateLogged = false;
        long bytes = 0;
        string ending = "finished";
        try
        {
            byte[] buffer = new byte[64 * 1024];
            Stream output = process.StandardOutput.BaseStream;
            int read;
            bool cues = response.ContentType == CueStreamType;
            while ((read = await output.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                ReadOnlyMemory<byte> chunk;
                if (pictures != null)
                {
                    // Whole display sets only, so each block it sends is complete.
                    chunk = pictures.Push(buffer.AsSpan(0, read));
                    if (chunk.IsEmpty)
                    {
                        continue;
                    }
                }
                else
                {
                    if (cues && buffer[read - 1] == (byte)'\n' && read < buffer.Length)
                    {
                        // See TailSubtitleAsync: end the cue now rather than when the next one is written.
                        buffer[read++] = (byte)'\n';
                    }

                    chunk = buffer.AsMemory(0, read);
                }

                if (progress != null)
                {
                    await progress.Lock.WaitAsync(ct).ConfigureAwait(false);
                }

                try
                {
                    await response.Body.WriteAsync(chunk, ct).ConfigureAwait(false);
                    await response.Body.FlushAsync(ct).ConfigureAwait(false);
                    if (progress != null)
                    {
                        ReadOnlySpan<byte> last = chunk.Span;
                        progress.AtCueBoundary = last[^1] == (byte)'\n' && (last.Length < 2 || last[^2] == (byte)'\n');
                    }
                }
                finally
                {
                    progress?.Lock.Release();
                }

                if (!wrote)
                {
                    _log.LogInformation("AIO Stream: {Kind} of {File} sent its first data after {Seconds:0.0} s", kind, name, clock.Elapsed.TotalSeconds);
                }

                wrote = true;
                bytes += read;
                sent?.Invoke();
                if (!rateLogged && !cues && clock.Elapsed.TotalSeconds >= 10)
                {
                    // How fast the browser takes it: well under the file's bitrate points at the network.
                    rateLogged = true;
                    _log.LogInformation("AIO Stream: {Kind} of {File} sent {MB:0.0} MB in its first {Seconds:0} s", kind, name, bytes / 1048576.0, clock.Elapsed.TotalSeconds);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            ending = "stopped by the page";
        }
        finally
        {
            Kill(process);
            await drain.ConfigureAwait(false);
        }

        string error = Tail(stderr.ToString());
        _log.LogInformation(
            "AIO Stream: {Kind} of {File} {Ending} after {Seconds:0} s, {MB:0.0} MB sent{Error}",
            kind,
            name,
            ending,
            clock.Elapsed.TotalSeconds,
            bytes / 1048576.0,
            error.Length > 0 ? ": " + error : string.Empty);
        // A stretch of a PGS track can hold no pictures at all (the .sup format has no header): only an error counts.
        if (!wrote && !ct.IsCancellationRequested && (pictures == null || error.Length > 0))
        {
            _log.LogWarning("AIO Stream: ffmpeg produced no output for {File}: {Error}", name, error);
            if (!response.HasStarted)
            {
                response.StatusCode = StatusCodes.Status502BadGateway;
            }
        }

        return wrote;
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(string exe, List<string> args, TimeSpan timeout, CancellationToken ct, byte[]? stdin = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using Process process = Start(exe, args, redirectInput: stdin != null);
        var stderr = new StringBuilder();
        Task drain = DrainAsync(process.StandardError, stderr);
        try
        {
            if (stdin != null)
            {
                await process.StandardInput.BaseStream.WriteAsync(stdin, cts.Token).ConfigureAwait(false);
                process.StandardInput.Close();
            }

            string stdout = await process.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            await drain.ConfigureAwait(false);
            return (process.ExitCode, stdout, stderr.ToString());
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            return (-1, string.Empty, "timed out");
        }
    }

    private static Process Start(string exe, List<string> args, bool redirectInput)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectInput,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }

        return Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg didn't start.");
    }

    private static async Task DrainAsync(StreamReader reader, StringBuilder into, Func<string, Task<bool>>? handled = null)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if (handled != null && await handled(line).ConfigureAwait(false))
                {
                    continue;
                }

                if (into.Length < 8000)
                {
                    into.AppendLine(line);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    /// <summary>The end of ffmpeg's error output for the log, without URLs (they can carry debrid tokens).</summary>
    private static string Tail(string text)
    {
        text = Regex.Replace(text, @"https?://\S+", "<url>", RegexOptions.CultureInvariant).Trim();
        return text.Length > 600 ? text[^600..] : text;
    }

    private static double FrameRate(JsonObject stream)
    {
        foreach (string key in new[] { "avg_frame_rate", "r_frame_rate" })
        {
            string[] parts = (stream[key]?.ToString() ?? string.Empty).Split('/');
            if (parts.Length == 2 && int.TryParse(parts[0], out int num) && int.TryParse(parts[1], out int den)
                && num > 0 && den > 0 && (double)num / den <= 1000)
            {
                return (double)num / den;
            }
        }

        return 0;
    }

    private static int VideoDepth(string? bits, string pix, string profile)
    {
        // Some decoders return "0" or "N/A". Match the depth suffix, not the 10 in yuv410p.
        if (int.TryParse(bits, out int depth) && depth is >= 8 and <= 16)
        {
            return depth;
        }

        Match match = Regex.Match(pix, @"(?:p|p0|p2|p4|gray)(9|10|12|14|16)(?:le|be)?$", RegexOptions.CultureInvariant);
        if (match.Success)
        {
            return int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        return profile.Contains("10", StringComparison.Ordinal) ? 10 : 8;
    }

    /// <summary>What a track takes, in bits per second (0: unknown). MKV has it only in tags, which its usual muxer adds ("BPS", formerly "BPS-eng").</summary>
    public static long TrackBitrate(JsonObject stream)
    {
        IEnumerable<string?> found = (stream["tags"] as JsonObject ?? []).Where(t => t.Key == "BPS" || t.Key.StartsWith("BPS-", StringComparison.Ordinal)).Select(t => t.Value?.ToString());
        foreach (string? text in found.Prepend(stream["bit_rate"]?.ToString()))
        {
            if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long rate) && rate > 0)
            {
                return rate;
            }
        }

        return 0;
    }

    /// <summary>ffprobe JSON down to what the player decides with.</summary>
    private static JsonObject? Normalise(JsonObject? root)
    {
        if (root == null)
        {
            return null;
        }

        var result = new JsonObject();
        JsonObject? format = root["format"] as JsonObject;
        result["container"] = format?["format_name"]?.GetValue<string>() ?? string.Empty;
        if (double.TryParse(format?["duration"]?.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out double duration))
        {
            result["duration"] = duration;
        }

        // Overall bitrate (bits per second), for the page's bitrate limit.
        if (long.TryParse(format?["bit_rate"]?.GetValue<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long bitrate) && bitrate > 0)
        {
            result["bitrate"] = bitrate;
        }
        else if (duration > 0 && long.TryParse(format?["size"]?.GetValue<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long size) && size > 0)
        {
            result["bitrate"] = (long)(size * 8 / duration);
        }

        var audio = new JsonArray();
        var subs = new JsonArray();
        int a = 0, s = 0;
        foreach (JsonObject stream in (root["streams"] as JsonArray ?? []).OfType<JsonObject>())
        {
            string kind = stream["codec_type"]?.GetValue<string>() ?? string.Empty;
            string codec = stream["codec_name"]?.GetValue<string>() ?? string.Empty;
            JsonObject? tags = stream["tags"] as JsonObject;
            JsonObject? disposition = stream["disposition"] as JsonObject;
            string lang = tags?["language"]?.GetValue<string>() ?? string.Empty;
            string title = tags?["title"]?.GetValue<string>() ?? string.Empty;
            bool isDefault = disposition?["default"]?.GetValue<int>() == 1;
            bool forced = disposition?["forced"]?.GetValue<int>() == 1;
            bool picture = disposition?["attached_pic"]?.GetValue<int>() == 1;

            switch (kind)
            {
                case "video" when result["video"] == null && !picture:
                {
                    string pix = stream["pix_fmt"]?.GetValue<string>() ?? string.Empty;
                    string profile = stream["profile"]?.GetValue<string>() ?? string.Empty;
                    string transfer = stream["color_transfer"]?.ToString() ?? string.Empty;
                    string range = transfer switch { "smpte2084" => "PQ", "arib-std-b67" => "HLG", _ => string.Empty };
                    result["video"] = new JsonObject
                    {
                        ["codec"] = codec,
                        ["profile"] = profile,
                        ["level"] = stream["level"]?.GetValue<int>() ?? -1,
                        ["tag"] = stream["codec_tag_string"]?.ToString() ?? string.Empty,
                        ["pixFmt"] = pix,
                        ["bitDepth"] = VideoDepth(stream["bits_per_raw_sample"]?.ToString(), pix, profile),
                        ["frameRate"] = FrameRate(stream),
                        ["range"] = range,
                        ["primaries"] = stream["color_primaries"]?.ToString() ?? string.Empty,
                        ["width"] = stream["width"]?.GetValue<int>() ?? 0,
                        ["height"] = stream["height"]?.GetValue<int>() ?? 0,
                        ["hdr"] = range.Length > 0,
                        ["bitrate"] = TrackBitrate(stream),
                    };
                    break;
                }
                case "audio":
                    audio.Add(new JsonObject
                    {
                        ["index"] = a++,
                        ["codec"] = codec,
                        ["profile"] = stream["profile"]?.GetValue<string>() ?? string.Empty,
                        ["channels"] = stream["channels"]?.GetValue<int>() ?? 0,
                        ["bitrate"] = TrackBitrate(stream),
                        ["lang"] = lang,
                        ["title"] = title,
                        ["isDefault"] = isDefault,
                    });
                    break;
                case "subtitle":
                    subs.Add(new JsonObject
                    {
                        ["index"] = s++,
                        ["codec"] = codec,
                        ["lang"] = lang,
                        ["title"] = title,
                        ["isDefault"] = isDefault,
                        ["isForced"] = forced,
                        ["text"] = TextSubtitleCodecs.Contains(codec),
                    });
                    break;
            }
        }

        result["audio"] = audio;
        result["subs"] = subs;

        // The file's chapters, for the page's skip intro / ending (an "OP" or "ED" chapter).
        var chapters = new JsonArray();
        foreach (JsonObject chapter in (root["chapters"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (double.TryParse(chapter["start_time"]?.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out double start)
                && double.TryParse(chapter["end_time"]?.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out double end)
                && end > start)
            {
                chapters.Add(new JsonObject { ["start"] = start, ["end"] = end, ["title"] = (chapter["tags"] as JsonObject)?["title"]?.GetValue<string>() ?? string.Empty });
            }
        }

        result["chapters"] = chapters;
        return result;
    }
}

/// <summary>
/// How far a subtitle extraction has read the file, from the framecrc lines of its audio on stderr, passed
/// on to the page as WebVTT NOTE blocks written between cues.
/// </summary>
internal sealed class ReadProgress
{
    private double _timeBase = 0.001;
    private double _sent = double.MinValue;

    /// <summary>Held while writing to the response, so a note never lands inside a cue.</summary>
    public SemaphoreSlim Lock { get; } = new(1, 1);

    /// <summary>Whether what was written last ended a cue (or the header).</summary>
    public bool AtCueBoundary { get; set; }

    /// <summary>Where reading should end (file time, seconds); <see cref="Past"/> once it has.</summary>
    public double StopAt { get; init; } = double.PositiveInfinity;

    /// <summary>Whether ffmpeg has read past <see cref="StopAt"/>.</summary>
    public bool Past { get; private set; }

    /// <summary>Handles a stderr line; true when it was one of the progress lines.</summary>
    public async Task<bool> OnLineAsync(string line, HttpResponse response, CancellationToken ct)
    {
        if (line.StartsWith("#tb 0:", StringComparison.Ordinal))
        {
            string[] parts = line[6..].Trim().Split('/');
            if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && n > 0 && d > 0)
            {
                _timeBase = n / d;
            }

            return true;
        }

        if (line.StartsWith('#'))
        {
            return true;
        }

        if (!line.StartsWith("0,", StringComparison.Ordinal))
        {
            return false;
        }

        string[] fields = line.Split(',');
        if (fields.Length < 2 || !long.TryParse(fields[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long dts))
        {
            return true;
        }

        double seconds = dts * _timeBase;
        if (seconds >= StopAt)
        {
            Past = true;
            return true;
        }

        if (seconds - _sent < 2 || !AtCueBoundary)
        {
            return true;
        }

        try
        {
            await Lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (AtCueBoundary)
                {
                    _sent = seconds;
                    await response.Body.WriteAsync(Encoding.UTF8.GetBytes("NOTE read " + seconds.ToString("0.0", CultureInfo.InvariantCulture) + "\n\n"), ct).ConfigureAwait(false);
                    await response.Body.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                Lock.Release();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The page went away.
        }

        return true;
    }
}

/// <summary>A running remux for one player page, and the subtitle files it writes.</summary>
public sealed class PlaybackSession : IDisposable
{
    private readonly CancellationTokenSource _cts;

    public PlaybackSession(string ticketId, double start, CancellationTokenSource cts)
    {
        TicketId = ticketId;
        Start = start;
        _cts = cts;
        Token = cts.Token;
    }

    public string Id { get; } = Guid.NewGuid().ToString("N");

    public string TicketId { get; }

    public double Start { get; }

    public CancellationToken Token { get; }

    public ConcurrentDictionary<int, string> SubtitleFiles { get; } = new();

    /// <summary>The segments, when this remux is played as HLS.</summary>
    public HlsStream? Hls { get; set; }

    /// <summary>What the page asked for, and its place among the conversions, when played as HLS.</summary>
    internal StreamWanted? Wanted { get; init; }

    internal Conversions.Slot? Slot { get; init; }

    /// <summary>The newest request waiting for the stream to be ready.</summary>
    internal volatile object? WaitedForBy;

    private volatile bool _done;

    public bool Done
    {
        get => _done;
        set => _done = value;
    }

    public void Cancel()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose() => _cts.Dispose();
}

/// <summary>Everything that makes one HLS stream different from another.</summary>
internal sealed record StreamWanted(string Ticket, double Start, int Audio, bool Transcode, long Bitrate, int Quality);

/// <summary>A start the player page has since replaced with a newer one (it sends a number, g, with each).</summary>
public sealed class StaleStartException : Exception
{
    public StaleStartException()
        : base("A newer start replaced this one.")
    {
    }
}
