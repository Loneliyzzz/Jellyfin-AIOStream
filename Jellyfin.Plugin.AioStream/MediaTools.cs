using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.Http;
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
    private readonly ILogger<MediaTools> _log;

    public MediaTools(IFfmpegPaths paths, ILogger<MediaTools> log)
    {
        _paths = paths;
        _log = log;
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

            string url = await TicketStore.ResolveAsync(ticket, false, ct).ConfigureAwait(false);
            var args = new List<string> { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", "-probesize", "20000000", "-analyzeduration", "15000000" };
            AddInput(args, ticket, url, null);
            (int code, string stdout, string stderr) = await RunAsync(ffprobe, args, TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
            if (code != 0 || string.IsNullOrWhiteSpace(stdout))
            {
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

        string url = await TicketStore.ResolveAsync(ticket, false, ct).ConfigureAwait(false);
        var args = new List<string>
        {
            "-v", "error", "-select_streams", "v:0", "-skip_frame", "nokey", "-show_entries", "frame=pts_time,best_effort_timestamp_time",
            "-of", "json", "-read_intervals", seconds.ToString("0.###", CultureInfo.InvariantCulture) + "%+#1",
        };
        AddInput(args, ticket, url, null);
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
    public async Task RemuxAsync(StreamTicket ticket, HttpResponse response, double start, int audio, bool transcodeVideo, CancellationToken ct)
    {
        string ffmpeg = _paths.Ffmpeg ?? throw new InvalidOperationException("Jellyfin's ffmpeg wasn't found.");
        string url = await TicketStore.ResolveAsync(ticket, false, ct).ConfigureAwait(false);

        JsonObject? probe = ticket.Probe == null ? null : JsonNode.Parse(ticket.Probe) as JsonObject;
        string videoCodec = probe?["video"]?["codec"]?.GetValue<string>() ?? string.Empty;
        JsonNode? audioTrack = (probe?["audio"] as JsonArray)?.FirstOrDefault(a => a?["index"]?.GetValue<int>() == audio);
        string audioCodec = audioTrack?["codec"]?.GetValue<string>() ?? string.Empty;
        int channels = audioTrack?["channels"]?.GetValue<int>() ?? 0;

        // ffmpeg seeks ~0.13 s before -ss when a file has B-frames, so seeking exactly onto a keyframe lands
        // on the one before it (often 10 s earlier). Seeking a little past it and keeping the source
        // timestamps (-copyts), shifted by exactly the keyframe time, makes output 0 = that keyframe.
        double seek = start > 0 && !transcodeVideo ? start + 0.25 : start;
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-copyts" };
        AddInput(args, ticket, url, seek);
        args.AddRange(["-map", "0:v:0", "-map", "0:a:" + Math.Max(0, audio).ToString(CultureInfo.InvariantCulture) + "?"]);

        if (transcodeVideo)
        {
            int height = Math.Clamp(Plugin.Settings.MaxTranscodeHeight, 360, 2160);
            args.AddRange([
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "21", "-maxrate", "15M", "-bufsize", "30M",
                "-profile:v", "high", "-pix_fmt", "yuv420p",
                "-vf", $"scale=-2:'min({height},ih)'",
                "-force_key_frames", "expr:gte(t,n_forced*3)",
            ]);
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
        if (!transcodeVideo && audioCodec == "aac" && channels is > 0 and <= 2)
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
            "-f", "mp4", "-movflags", "frag_keyframe+empty_moov+default_base_moof", "-frag_duration", "2000000",
            "pipe:1",
        ]);

        response.ContentType = "video/mp4";
        response.Headers.CacheControl = "no-store";
        response.Headers["Accept-Ranges"] = "none";
        await PipeAsync(ffmpeg, args, response, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// One of the file's own subtitle tracks as WebVTT, read from <paramref name="start"/> onwards and
    /// sent cue by cue as ffmpeg reaches them. Times stay absolute (-copyts), so the page can merge
    /// the cues of several requests.
    /// </summary>
    public async Task ExtractSubtitleAsync(StreamTicket ticket, HttpResponse response, int track, double start, CancellationToken ct)
    {
        string ffmpeg = _paths.Ffmpeg ?? throw new InvalidOperationException("Jellyfin's ffmpeg wasn't found.");
        string url = await TicketStore.ResolveAsync(ticket, false, ct).ConfigureAwait(false);

        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-copyts" };
        AddInput(args, ticket, url, start);
        args.AddRange(["-map", "0:s:" + Math.Max(0, track).ToString(CultureInfo.InvariantCulture), "-c:s", "webvtt", "-flush_packets", "1", "-f", "webvtt", "pipe:1"]);

        response.ContentType = "text/vtt; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        await PipeAsync(ffmpeg, args, response, ct).ConfigureAwait(false);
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

        string text = Decode(bytes).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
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

    private static string Decode(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static void AddInput(List<string> args, StreamTicket ticket, string url, double? start)
    {
        if (ticket.Headers.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var kv in ticket.Headers)
            {
                if (kv.Key.IndexOfAny(['\r', '\n', ':']) < 0 && kv.Value.IndexOfAny(['\r', '\n']) < 0)
                {
                    sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
                }
            }

            if (sb.Length > 0)
            {
                args.AddRange(["-headers", sb.ToString()]);
            }
        }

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

    private async Task PipeAsync(string exe, List<string> args, HttpResponse response, CancellationToken ct)
    {
        response.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
        using Process process = Start(exe, args, redirectInput: false);
        var stderr = new StringBuilder();
        Task drain = DrainAsync(process.StandardError, stderr);
        bool wrote = false;
        try
        {
            byte[] buffer = new byte[64 * 1024];
            Stream output = process.StandardOutput.BaseStream;
            int read;
            while ((read = await output.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await response.Body.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                await response.Body.FlushAsync(ct).ConfigureAwait(false);
                wrote = true;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The browser seeked or closed the player.
        }
        finally
        {
            Kill(process);
            await drain.ConfigureAwait(false);
        }

        if (!wrote && !ct.IsCancellationRequested)
        {
            _log.LogWarning("AIO Stream: ffmpeg produced no output: {Error}", Tail(stderr.ToString()));
            if (!response.HasStarted)
            {
                response.StatusCode = StatusCodes.Status502BadGateway;
            }
        }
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

    private static async Task DrainAsync(StreamReader reader, StringBuilder into)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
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
                    string? bits = stream["bits_per_raw_sample"]?.GetValue<string>();
                    result["video"] = new JsonObject
                    {
                        ["codec"] = codec,
                        ["profile"] = stream["profile"]?.GetValue<string>() ?? string.Empty,
                        ["pixFmt"] = pix,
                        ["bitDepth"] = int.TryParse(bits, out int b) ? b : (pix.Contains("10", StringComparison.Ordinal) ? 10 : pix.Contains("12", StringComparison.Ordinal) ? 12 : 8),
                        ["width"] = stream["width"]?.GetValue<int>() ?? 0,
                        ["height"] = stream["height"]?.GetValue<int>() ?? 0,
                        ["hdr"] = (stream["color_transfer"]?.GetValue<string>() ?? string.Empty) is "smpte2084" or "arib-std-b67",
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
        return result;
    }
}
