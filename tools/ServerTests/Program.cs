using System.Net;
using Jellyfin.Plugin.AioStream;
using Microsoft.Extensions.Logging.Abstractions;

static void Is(bool ok, string what)
{
    if (!ok)
    {
        throw new Exception("FAILED: " + what);
    }
}

// Output heights for the qualities a viewer can pick.
Is(VideoEncoders.FitHeight(480, 1920, 1080) == 480, "480p of 16:9");
Is(VideoEncoders.FitHeight(720, 1920, 800) == 534, "720p of a wide 1080p film");
Is(VideoEncoders.FitHeight(1080, 3840, 1600) == 800, "1080p of a wide 4K film");
Is(VideoEncoders.FitHeight(480, 1440, 1080) == 480, "480p of 4:3");
Is(VideoEncoders.FitHeight(480, 0, 0) == 480, "size unknown");
Is(VideoEncoders.FitHeight(360, 1920, 816) % 2 == 0, "encoders need an even height");
Console.WriteLine("PASS output heights");

// HDR is shown as SDR once converted: without tone mapping it looks washed out.
Is(VideoEncoders.ToneMap(null, true, true) == null && VideoEncoders.ToneMap("", true, true) == null, "SDR is left alone");
Is(VideoEncoders.ToneMap("PQ", true, true) is { } pq && pq.StartsWith("tonemapx=", StringComparison.Ordinal) && !pq.Contains("zscale", StringComparison.Ordinal), "PQ (HDR10)");
Is(VideoEncoders.ToneMap("HLG", true, true) is { } hlg && hlg.StartsWith("zscale=", StringComparison.Ordinal) && hlg.Contains("tonemapx=", StringComparison.Ordinal), "HLG goes by way of PQ: directly it's too dark");
Is(VideoEncoders.ToneMap("HLG", true, false) is { } dark && dark.StartsWith("tonemapx=", StringComparison.Ordinal), "HLG without zscale");
Is(VideoEncoders.ToneMap("PQ", false, true) == null, "an ffmpeg without the filter: as before");
foreach (string? type in new[] { null, "nvenc", "qsv", "vaapi", "amf", "videotoolbox" })
{
    HardwareChoice? hw = type == null ? null : new HardwareChoice(type, null);
    string Filter(string? map)
    {
        List<string> args = VideoEncoders.Build(hw, 480, 1_500_000, map).Output;
        return args[args.IndexOf("-vf") + 1];
    }

    string plain = Filter(null), mapped = Filter("MAP");
    Is(!plain.Contains("MAP", StringComparison.Ordinal) && mapped.Replace(",MAP", string.Empty, StringComparison.Ordinal) == plain, $"{type ?? "CPU"}: only the mapping is added");
    int at = mapped.IndexOf("MAP", StringComparison.Ordinal);
    Is(at > mapped.IndexOf("scale=", StringComparison.Ordinal) && (type == null || at < mapped.IndexOf("format=", StringComparison.Ordinal)), $"{type ?? "CPU"}: after scaling, which leaves less to map, and before the encoder's format");
}

Console.WriteLine("PASS HDR to SDR");

// How much of a file each track takes: MP4 says so itself, MKV in tags its muxer adds.
static long Rate(string json) => MediaTools.TrackBitrate((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(json)!);
Is(Rate("""{"bit_rate":"5000000","tags":{"BPS":"1"}}""") == 5_000_000, "its own");
Is(Rate("""{"tags":{"language":"jpn","BPS":"1750123"}}""") == 1_750_123, "a tag");
Is(Rate("""{"bit_rate":"N/A","tags":{"BPS-eng":"640000"}}""") == 640_000, "an older muxer's tag");
Is(Rate("""{"tags":{"BPS":"x"}}""") == 0 && Rate("{}") == 0 && Rate("""{"bit_rate":"-5"}""") == 0, "unknown");
Console.WriteLine("PASS track bitrates");

// How many videos are converted at once.
var time = new TestTime();
var slots = new Conversions(time);
Conversions.Slot? a = slots.Take("a", 2), b = slots.Take("b", 2);
Is(a != null && b != null, "up to the limit");
Is(slots.Take("c", 2) == null && slots.IsFull("c", 2), "not past it");
Is(!slots.IsFull("a", 2) && slots.Take("a", 2) != null && slots.Active == 2, "a viewer's own seek or quality change replaces theirs");
Is(slots.Take("c", 0) != null, "0: no limit");
slots = new Conversions(time);
a = slots.Take("a", 1);
time.Pass(50);
a!.Touch();
time.Pass(50);
Is(slots.IsFull("b", 1), "one that's still being watched counts");
time.Pass(20);
Is(!slots.IsFull("b", 1), "one paused for a minute doesn't: it waits, and takes no CPU");
b = slots.Take("b", 1);
a.Touch();
Is(b != null && slots.Active == 2 && slots.IsFull("c", 1), "it counts again when it goes on, and isn't thrown out");
a.Dispose();
a.Dispose();
b!.Dispose();
Is(slots.Active == 0 && slots.Take("c", 1) != null, "finished: free again, once");
slots = new Conversions(time);
a = slots.Take("a", 1);
Conversions.Slot? again = slots.Take("a", 1);
a!.Dispose();
Is(again != null && slots.IsFull("b", 1), "the replaced one ending doesn't free the new one");
Is(slots.Take(null, 1) == null && new Conversions(time).Take(null, 1) != null, "a request that doesn't say whose it is");
var full = new Conversions(time);
int taken = 0;
Parallel.For(0, 50, i => { if (full.Take("p" + i, 5) != null) { Interlocked.Increment(ref taken); } });
Is(taken == 5, "asked for all at once");

// The conversion of a viewer's next episode, made before this one ends: others come first.
slots = new Conversions(time);
Is(slots.TakeNext("a", 1) is { } alone && slots.IsFull("b", 1) && !slots.IsFull("a", 1), "one place, and the viewer's own conversion is done: theirs");
Is(slots.TakeNext("a", 1) != null, "also when it's made anew (another quality)");
slots = new Conversions(time);
a = slots.Take("a", 1);
Is(slots.TakeNext("a", 1) == null && slots.TakeNext("a", 2) == null, "never the last place while their own still runs");
a!.Dispose();
Is(slots.TakeNext("a", 1) != null, "once it's done, they need only the one");
slots = new Conversions(time);
a = slots.Take("a", 3);
Conversions.Slot? upNext = slots.TakeNext("a", 3);
Is(upNext != null && !slots.IsFull("b", 3) && slots.Take("b", 3) != null && slots.IsFull("c", 3), "both count while both run, and one place was left");
Is(!slots.IsFull("a", 3) && slots.Take("a", 3) != null, "a viewer's own next one never keeps them waiting");
a!.Dispose();
Is(slots.TakeNext("c", 3) == null, "full: not for a next one either");
slots = new Conversions(time);
a = slots.Take("a", 2);
upNext = slots.TakeNext("a", 0);
Is(upNext != null, "0: no limit");
a!.Dispose();
Is(upNext!.Watch(2) && slots.Active == 1 && slots.TakeNext("a", 2) == null, "watched: it's their own now");
slots = new Conversions(time);
upNext = slots.TakeNext("a", 1);
time.Pass(61);
b = slots.Take("b", 1);
Is(b != null && !upNext!.Watch(1) && upNext.Watch(0) && upNext.Watch(2), "it waited so long that somebody else has the place: as full as for any other start");
upNext = slots.TakeNext("c", 0);
b!.Dispose();
a = slots.Take("a", 0);
a!.Dispose();
Is(upNext!.Watch(2), "room again");
Console.WriteLine("PASS conversions at once");

// Where a viewer is, for keeping one quality at home and one away.
static bool Local(IPAddress a) => a.ToString().StartsWith("192.168.", StringComparison.Ordinal) || a.ToString().StartsWith("172.18.", StringComparison.Ordinal) || IPAddress.IsLoopback(a);
static ViewerNetwork At(string direct, string? cloudflare = null, string? forwarded = null, string? real = null)
    => ViewerNetwork.Of(IPAddress.Parse(direct), cloudflare, forwarded, real, Local, "server");
Is(At("192.168.1.20") is { Place: "home", Id: null }, "on the local network");
Is(At("203.0.113.9").Place == "away", "straight from the internet");
Is(At("127.0.0.1").Place == "unknown", "a proxy that doesn't say who it's for");
Is(At("127.0.0.1", forwarded: "192.168.1.20").Place == "home", "a proxy, from the local network");
Is(At("127.0.0.1", cloudflare: "203.0.113.9") == At("203.0.113.9"), "a tunnel: the same network as without it");
Is(At("172.18.0.2", forwarded: "203.0.113.9, 172.18.0.1").Place == "away", "a proxy in a container, the first address is the viewer's");
Is(At("127.0.0.1", real: "203.0.113.9").Place == "away", "X-Real-IP");
Is(At("203.0.113.9", forwarded: "192.168.1.20").Place == "away", "a stranger can't claim to be at home");
Is(At("127.0.0.1", cloudflare: "nonsense", forwarded: "unknown").Place == "unknown", "addresses that aren't");
Is(At("127.0.0.1", forwarded: "203.0.113.9:51234") == At("203.0.113.9"), "with a port");
Is(At("127.0.0.1", forwarded: "[2001:db8:1:2::5]:443").Id == At("2001:db8:1:2:aaaa::1").Id, "IPv6: every device of a home has its own address in one /64");
Is(At("2001:db8:1:2::5").Id != At("2001:db8:1:3::5").Id && At("203.0.113.9").Id != At("203.0.113.10").Id, "other networks differ");
Is(At("::ffff:203.0.113.9") == At("203.0.113.9"), "IPv4 written as IPv6");
Is(At("203.0.113.9").Id is { Length: 16 } id && !id.Contains("203", StringComparison.Ordinal), "the page isn't given an address");
Is(ViewerNetwork.Of(IPAddress.Parse("203.0.113.9"), null, null, null, Local, "other").Id != At("203.0.113.9").Id, "nor one another server would recognise");
Is(ViewerNetwork.Of(null, null, null, null, Local, "server").Place == "unknown", "no address");
Console.WriteLine("PASS where a viewer is");

// What an iPhone is told about an HLS stream, from a real high-tier HEVC one (as ffmpeg hands it over).
string hlsFolder = Path.Combine(Path.GetTempPath(), "hls-" + Guid.NewGuid().ToString("N"));
using (var hls = new HlsStream(hlsFolder, ts: false, videoRange: "PQ", frameRate: 24000 / 1001.0))
{
    using var input = new MemoryStream(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "high-tier.mp4")));
    Is(await hls.SegmentAsync(input, TimeSpan.FromMinutes(1), null, CancellationToken.None) >= 2, "segments");
    Is(hls.SinceMaster < 0 && hls.PlaylistRequests == 0, "nothing asked for yet");
    string master = hls.MasterPlaylist()!;
    Is(hls.SinceMaster < 0, "making it isn't the player asking");
    Is(master.Contains("CODECS=\"hvc1.2.4.L150.", StringComparison.Ordinal) && !master.Contains(".H150", StringComparison.Ordinal), "high tier is written as Jellyfin does: iPhones ignore the stream otherwise. " + master);
    Is(master.Contains(",FRAME-RATE=23.976", StringComparison.Ordinal) && master.Contains(",RESOLUTION=160x90", StringComparison.Ordinal) && master.Contains(",VIDEO-RANGE=PQ", StringComparison.Ordinal), "size, frame rate and range. " + master);
    hls.MasterAsked();
    Is(hls.SinceMaster is >= 0 and < 5, "the player asked for it");
    Is(hls.Kept == (0, hls.MadeSeconds) && hls.MadeSeconds > 0, "all of it can be jumped to");
}

// Which part of a long one is there to jump to: what's far behind the player is deleted.
using (var hls = new HlsStream(hlsFolder + "-3", ts: false))
{
    Is(hls.Kept == (0, 0), "nothing yet");
    byte[] once = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "high-tier.mp4"))[..^148]; // without the index at its end
    byte[] fragments = once[3859..]; // after ftyp and moov
    var input = new MemoryStream();
    input.Write(once);
    while (input.Length < once.Length + (fragments.Length * 60L))
    {
        input.Write(fragments);
    }

    input.Position = 0;
    hls.Made = () => hls.SegmentPath(hls.Count - 1); // the player keeps up
    await hls.SegmentAsync(input, TimeSpan.FromMinutes(1), null, CancellationToken.None);
    (double from, double until) = hls.Kept;
    Is(until == hls.MadeSeconds && until > 240, "to the last one made: " + hls.Kept);
    Is(until - from is >= 180 and < 200, "three minutes behind the player are kept: " + hls.Kept);
}

// One made before anybody watches it: enough to start with, and the rest once it's asked for.
using (var hls = new HlsStream(hlsFolder + "-4", ts: false))
{
    byte[] once = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "high-tier.mp4"))[..^148];
    byte[] fragments = once[3859..];
    var input = new MemoryStream();
    input.Write(once);
    while (input.Length < once.Length + (fragments.Length * 60L))
    {
        input.Write(fragments);
    }

    input.Position = 0;
    using var stop = new CancellationTokenSource();
    Task making = hls.SegmentAsync(input, TimeSpan.FromMinutes(1), null, stop.Token);
    Is(await hls.Ready.WaitAsync(TimeSpan.FromSeconds(10)), "ready without anyone asking");
    await Task.Delay(1500);
    double unwatched = hls.MadeSeconds;
    Is(unwatched is >= 20 and <= 45 && !making.IsCompleted, "it waits after half a minute of video: " + unwatched);
    hls.Playlist();
    await Task.Delay(1500);
    Is(hls.MadeSeconds is >= 110 and <= 140, "asked for: on, as far ahead as any other: " + hls.MadeSeconds);
    stop.Cancel();
    try { await making; } catch (OperationCanceledException) { }
}

using (var unknown = new HlsStream(hlsFolder + "-2", ts: false))
{
    using var input = new MemoryStream(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "high-tier.mp4")));
    await unknown.SegmentAsync(input, TimeSpan.FromMinutes(1), null, CancellationToken.None);
    Is(!unknown.MasterPlaylist()!.Contains("FRAME-RATE", StringComparison.Ordinal), "frame rate unknown: left out");
}

Console.WriteLine("PASS what an iPhone is told");

// The next episode's stream, made while this one still plays, and taken over by the page's own start of it.
string ffmpeg = Path.Combine(Path.GetTempPath(), "ffmpeg-" + Guid.NewGuid().ToString("N"));
File.WriteAllText(ffmpeg, $"#!/bin/sh\nsleep 1\n[ -e '{ffmpeg}.broken' ] && exit 1\necho >> '{ffmpeg}.ran'\ncat '{Path.Combine(AppContext.BaseDirectory, "high-tier.mp4")}'\n");
if (!OperatingSystem.IsWindows())
{
    File.SetUnixFileMode(ffmpeg, UnixFileMode.UserRead | UnixFileMode.UserExecute);
}

var tickets = new TicketStore();
using (var sources = new SourceCache(tickets, NullLogger<SourceCache>.Instance))
{
    var media = new MediaTools(new TestFfmpeg(ffmpeg), new TestServer(), sources, new Conversions(TimeProvider.System), NullLogger<MediaTools>.Instance);
    long g = 0;
    StreamTicket Episode(int n)
    {
        StreamTicket t = tickets.Create("https://example.test/" + n, null, n + ".mkv");
        t.Probe = """{"container":"matroska","video":{"codec":"hevc"}}""";
        return t;
    }

    Task<string?> Play(StreamTicket t, bool next = false, double at = 0, int audio = 0, long bitrate = 0, int quality = 0, string player = "p", CancellationToken ct = default)
        => media.StartHlsAsync(t, at, audio, false, player, bitrate, quality, ++g, next, ct);
    static async Task<bool> Soon(Func<bool> done)
    {
        for (int i = 0; i < 40 && !done(); i++)
        {
            await Task.Delay(50);
        }

        return done();
    }

    StreamTicket one = Episode(1), two = Episode(2);
    string playing = (await Play(one))!, ahead = (await Play(two, next: true, quality: 720))!;
    Is(playing != ahead && media.Hls(playing) != null && media.Hls(ahead) != null, "this episode goes on");
    var clock = System.Diagnostics.Stopwatch.StartNew();
    Is(await Play(two, quality: 720) == ahead && clock.ElapsedMilliseconds < 500, "the page's own start gets it, at once");
    Is(await Soon(() => media.Hls(playing) == null) && media.Hls(ahead) != null, "in place of the last one");
    Is((await media.WaitForSessionAsync("p", two.Id, 0, CancellationToken.None))?.Id == ahead, "its subtitles are found");
    string after = (await Play(Episode(2 + 8), next: true))!;
    await Task.Delay(300);
    Is(media.Hls(ahead) != null && media.Hls(after) != null, "the one after it is made beside it");
    string moved = (await Play(two, at: 60, quality: 720))!;
    Is(moved != ahead && await Soon(() => media.Hls(ahead) == null), "a jump replaces it like any other");

    foreach ((string what, Func<StreamTicket, Task<string?>> start) in new (string, Func<StreamTicket, Task<string?>>)[]
    {
        ("another audio track", t => Play(t, audio: 1, quality: 720)), ("another quality", t => Play(t, quality: 480)), ("another limit", t => Play(t, quality: 720, bitrate: 1_000_000)),
        ("another place", t => Play(t, at: 30, quality: 720)), ("another episode", _ => Play(Episode(9), quality: 720)), ("another viewer", t => Play(t, quality: 720, player: "q"))
    })
    {
        StreamTicket t = Episode(3);
        ahead = (await Play(t, next: true, quality: 720))!;
        Is(await start(t) is { } started && started != ahead && media.Hls(ahead) != null, what + ": not that one");
    }

    string replaced = ahead;
    ahead = (await Play(Episode(4), next: true))!;
    Is(await Soon(() => media.Hls(replaced) == null) && media.Hls(ahead) != null, "a page has one at a time");
    media.StopHls(ahead);
    Is(await Play(Episode(4)) is { } anew && anew != ahead, "one that was stopped isn't handed out");
    File.WriteAllText(ffmpeg + ".broken", "");
    Is(await Play(Episode(11), next: true) == null, "it can't be made");
    File.Delete(ffmpeg + ".broken");
    Is(await Play(Episode(11)) != null, "played: tried again");

    // Pressed while it's still being made.
    using (var asked = new CancellationTokenSource())
    {
        Task<string?> making = Play(Episode(5), next: true, ct: asked.Token);
        Task<string?> own = Play(Episode(5));
        asked.Cancel();
        Is(await own is { } waited && media.Hls(waited) != null, "it's waited for, whatever happens to the request that began it");
        try { await making; } catch (OperationCanceledException) { }
    }

    // Given up before anyone wanted it (the page was closed): ffmpeg is stopped, for a next episode or any other start.
    foreach (bool next in new[] { true, false })
    {
        using var asked = new CancellationTokenSource();
        Task<string?> making = Play(Episode(6), next, ct: asked.Token);
        await Task.Delay(200);
        File.Delete(ffmpeg + ".ran");
        asked.Cancel();
        try { await making; } catch (OperationCanceledException) { }
        await Task.Delay(1500);
        Is(!File.Exists(ffmpeg + ".ran"), "nobody waits for it: stopped");
    }

    ahead = (await Play(Episode(7), next: true))!;
    await Play(Episode(8));
    g -= 2;
    bool stale = false;
    try { await Play(Episode(7)); } catch (StaleStartException) { stale = true; }
    Is(stale && media.Hls(ahead) != null, "an older start doesn't take it");
}

File.Delete(ffmpeg);
File.Delete(ffmpeg + ".ran");
Console.WriteLine("PASS the next episode's stream");

// Fonts attached to a file, as they're sent.
var fonts = new FontSet();
byte[] plainFont = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("glyf loca hmtx ", 5000)));
byte[] packedFont = System.Security.Cryptography.RandomNumberGenerator.GetBytes(50_000);
Is(fonts.Add(plainFont) == 0 && fonts.Add(packedFont) == 1 && fonts.Add([.. plainFont]) == 0 && fonts.Data.Count == 2, "the same font twice is one");
Is(fonts.Hashes[0].Length == 64 && fonts.Hashes[0] != fonts.Hashes[1], "named by their content");
Is(fonts.Find(fonts.Hashes[1]) == 1 && fonts.Find("0") == -1, "found by it");
(byte[] sent, bool gzip) = fonts.Sent(0, gzip: true);
Is(gzip && sent.Length < plainFont.Length / 2, "smaller");
using (var unzipped = new MemoryStream())
{
    using var zip = new System.IO.Compression.GZipStream(new MemoryStream(sent), System.IO.Compression.CompressionMode.Decompress);
    zip.CopyTo(unzipped);
    Is(unzipped.ToArray().AsSpan().SequenceEqual(plainFont), "and whole");
}

Is(ReferenceEquals(fonts.Sent(0, gzip: true).Data, sent), "compressed once");
Is(fonts.Sent(0, gzip: false) == (plainFont, false), "a browser that takes no gzip");
Is(fonts.Sent(1, gzip: true) == (packedFont, false), "one that doesn't get smaller");
Console.WriteLine("PASS fonts");

// Subtitle lines kept on disk.
string folder = Path.Combine(Path.GetTempPath(), "store-" + Guid.NewGuid().ToString("N"));
var head = new byte[20000]; Random.Shared.NextBytes(head);
var other = (byte[])head.Clone(); other[100] ^= 1;
var past = (byte[])head.Clone(); past[17000] ^= 1;
string key = SubtitleStore.KeyOf(1000, head)!;
Is(key == SubtitleStore.KeyOf(1000, head[..16384]), "the same file, however much of its start was read");
Is(key == SubtitleStore.KeyOf(1000, past), "only the first 16 KB count");
Is(key != SubtitleStore.KeyOf(1001, head) && key != SubtitleStore.KeyOf(1000, other), "another size or start is another file");
Is(SubtitleStore.KeyOf(1000, head[..500]) == null && SubtitleStore.KeyOf(-1, head) == null, "too little known: not kept");

var store = new SubtitleStore(folder, NullLogger.Instance);
Is(store.Load(key, 3).Count == 0, "nothing kept yet");
store.Save(key, 3, new Dictionary<long, SubLine> { [10] = new(1000, 500, "0,0,Default,,0,0,0,,Héllo {\\i1}日本"), [20] = new(2000, 700, "b") });
var back = new SubtitleStore(folder, NullLogger.Instance).Load(key, 3);
Is(back.Count == 2 && back[10] == new SubLine(1000, 500, "0,0,Default,,0,0,0,,Héllo {\\i1}日本") && back[20].DurationMs == 700, "read back after a restart");
Is(store.Load(key, 4).Count == 0 && store.Load("0123", 3).Count == 0, "tracks and files apart");
store.Save(key, 3, new Dictionary<long, SubLine> { [30] = new(3000, 1, "c") });
Is(store.Load(key, 3).Count == 3, "another viewer's lines are added, not replaced");
Is(!Directory.GetFiles(folder, "*.tmp").Any(), "no leftovers");

string file = Directory.GetFiles(folder).Single();
File.WriteAllText(file, "not gzip");
Is(store.Load(key, 3).Count == 0, "a damaged file counts as none");
store.Save(key, 3, new Dictionary<long, SubLine> { [10] = new(1000, 500, "a") });
Is(store.Load(key, 3).Count == 1, "and is replaced");

File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-20));
store.Load(key, 3);
Is(File.GetLastWriteTimeUtc(file) > DateTime.UtcNow.AddMinutes(-1), "used: kept longer");

var small = new SubtitleStore(folder + "-s", NullLogger.Instance, 3000);
for (ulong t = 0; t < 8; t++)
{
    small.Save(key, t, new Dictionary<long, SubLine> { [1] = new(1, 1, Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(700))) });
    if (t < 7) File.SetLastWriteTimeUtc(Directory.GetFiles(folder + "-s", $"*-{t}.*").Single(), DateTime.UtcNow.AddHours(-20 + (int)t));
}
small.Trim();
Is(new DirectoryInfo(folder + "-s").GetFiles().Sum(f => f.Length) <= 3000, "kept under the limit");
Is(small.Load(key, 7).Count == 1 && small.Load(key, 0).Count == 0, "the longest unused go first");

File.WriteAllText(folder + "-f", "");
var none = new SubtitleStore(Path.Combine(folder + "-f", "x"), NullLogger.Instance);
none.Save(key, 1, new Dictionary<long, SubLine> { [1] = new(1, 1, "a") });
Is(none.Load(key, 1).Count == 0, "a folder that can't be written: no error");
var many = Enumerable.Range(0, 8).Select(i => Task.Run(() => store.Save(key, 9, new Dictionary<long, SubLine> { [i] = new(i, 1, "x") }))).ToArray();
Task.WaitAll(many);
Is(store.Load(key, 9).Count == 8, "saved at once by several: all kept");

Directory.Delete(folder, true);
Console.WriteLine("PASS subtitle store");

internal sealed record TestFfmpeg(string? Ffmpeg) : IFfmpegPaths
{
    public string? Ffprobe => null;
}

internal sealed class TestServer : IServerSettings
{
    public HardwareChoice? Hardware => null;

    public long InternetBitrateLimit => 0;

    public bool HasFilter(string name) => false;

    public bool IsLocal(Microsoft.AspNetCore.Http.HttpContext context) => true;

    public ViewerNetwork NetworkOf(Microsoft.AspNetCore.Http.HttpContext context, string salt) => throw new NotSupportedException();
}

internal sealed class TestTime : TimeProvider
{
    private long _ticks = 1_000_000_000;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _ticks;

    public void Pass(int seconds) => _ticks += seconds * TimeSpan.TicksPerSecond;
}
