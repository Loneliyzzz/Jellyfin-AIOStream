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
