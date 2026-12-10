using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// Talks to the AIOStreams addon with the Stremio addon protocol: manifest, catalog, meta, stream
/// and subtitles resources. Responses are cached briefly; streams for a short time only, since the
/// addon re-scrapes and debrid links age.
/// </summary>
public sealed class AioClient
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(15),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private readonly ConcurrentDictionary<string, (DateTime Expires, string Json)> _cache = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _inflight = new();
    private readonly ILogger<AioClient> _log;

    static AioClient()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin-AioStream/1.0");
    }

    public AioClient(ILogger<AioClient> log)
    {
        _log = log;
    }

    /// <summary>The addon's base URL (the manifest URL without /manifest.json), or null if it isn't one.</summary>
    public static string? BaseUrl(string? manifestUrl)
    {
        string url = (manifestUrl ?? string.Empty).Trim();
        if (url.StartsWith("stremio://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url["stremio://".Length..];
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        string path = uri.GetLeftPart(UriPartial.Path);
        const string Suffix = "/manifest.json";
        return path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) ? path[..^Suffix.Length] : null;
    }

    /// <summary>One Stremio path segment, escaped the way Stremio clients do.</summary>
    public static string Segment(string value) => Uri.EscapeDataString(value);

    /// <summary>The "extra" path segment: search=…&amp;skip=…&amp;genre=….</summary>
    public static string? Extra(string? search, int skip, string? genre)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(genre))
        {
            parts.Add("genre=" + Uri.EscapeDataString(genre.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            parts.Add("search=" + Uri.EscapeDataString(search.Trim()));
        }

        if (skip > 0)
        {
            parts.Add("skip=" + skip.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return parts.Count == 0 ? null : string.Join('&', parts);
    }

    public Task<JsonObject?> GetManifestAsync(CancellationToken ct)
        => GetObjectAsync("manifest.json", TimeSpan.FromMinutes(10), ct);

    public Task<JsonObject?> GetCatalogAsync(string type, string id, string? extra, CancellationToken ct)
        => GetObjectAsync(
            $"catalog/{Segment(type)}/{Segment(id)}{(extra == null ? string.Empty : "/" + extra)}.json",
            TimeSpan.FromMinutes(Math.Max(1, Plugin.Settings.CacheMinutes)),
            ct);

    public Task<JsonObject?> GetMetaAsync(string type, string id, CancellationToken ct)
        => GetObjectAsync(
            $"meta/{Segment(type)}/{Segment(id)}.json",
            TimeSpan.FromMinutes(Math.Max(1, Plugin.Settings.CacheMinutes)),
            ct);

    public async Task<JsonObject?> GetStreamsAsync(string type, string id, CancellationToken ct)
    {
        string path = $"stream/{Segment(type)}/{Segment(id)}.json";
        JsonObject? reply = await GetObjectAsync(path, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);

        // A list with nothing playable (every addon failed, timed out or found nothing) isn't kept: trying
        // again asks AIOStreams again, as an addon that was down a moment ago may answer now.
        if (!HasPlayable(reply) && BaseUrl(Plugin.Settings.ManifestUrl) is { } baseUrl)
        {
            _cache.TryRemove(baseUrl + "/" + path, out _);
        }

        return reply;
    }

    private static bool HasPlayable(JsonObject? reply)
        => (reply?["streams"] as JsonArray ?? []).OfType<JsonObject>()
            .Any(s => s["streamData"]?["error"] == null && s["url"] is JsonValue v && v.TryGetValue(out string? url) && TicketStore.IsHttp(url));

    public Task<JsonObject?> GetSubtitlesAsync(string type, string id, CancellationToken ct)
        => GetObjectAsync($"subtitles/{Segment(type)}/{Segment(id)}.json", TimeSpan.FromMinutes(30), ct);

    /// <summary>Checks a manifest URL without saving it (settings page "Test").</summary>
    public static async Task<(bool Ok, string Message, JsonObject? Manifest)> TestAsync(string manifestUrl, CancellationToken ct)
    {
        string? baseUrl = BaseUrl(manifestUrl);
        if (baseUrl == null)
        {
            return (false, "That isn't a manifest URL. It should start with http(s):// and end with /manifest.json.", null);
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            string json = await Http.GetStringAsync(baseUrl + "/manifest.json", cts.Token).ConfigureAwait(false);
            if (JsonNode.Parse(json) is not JsonObject manifest || manifest["id"] == null)
            {
                return (false, "The URL answered, but not with an addon manifest.", null);
            }

            return (true, "OK", manifest);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return (false, "Couldn't load the manifest: " + ex.Message, null);
        }
    }

    public void ClearCache() => _cache.Clear();

    private async Task<JsonObject?> GetObjectAsync(string path, TimeSpan cacheFor, CancellationToken ct)
    {
        string? json = await GetJsonAsync(path, cacheFor, ct).ConfigureAwait(false);
        if (json == null)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private async Task<string?> GetJsonAsync(string path, TimeSpan cacheFor, CancellationToken ct)
    {
        string? baseUrl = BaseUrl(Plugin.Settings.ManifestUrl);
        if (baseUrl == null)
        {
            throw new AddonNotConfiguredException();
        }

        string url = baseUrl + "/" + path;
        if (_cache.TryGetValue(url, out var hit) && hit.Expires > DateTime.UtcNow)
        {
            return hit.Json;
        }

        // One request per URL at a time: the stream resource can take a while and the page may ask twice.
        var lazy = _inflight.GetOrAdd(url, u => new Lazy<Task<string>>(() => FetchAsync(u)));
        try
        {
            string json = await lazy.Value.WaitAsync(ct).ConfigureAwait(false);
            if (cacheFor > TimeSpan.Zero)
            {
                _cache[url] = (DateTime.UtcNow + cacheFor, json);
                if (_cache.Count > 2000)
                {
                    foreach (var kv in _cache.Where(kv => kv.Value.Expires < DateTime.UtcNow).ToList())
                    {
                        _cache.TryRemove(kv.Key, out _);
                    }
                }
            }

            return json;
        }
        catch (HttpRequestException ex)
        {
            _log.LogWarning("AIO Stream: addon request failed ({Status}) for {Path}", ex.StatusCode, Redact(path));
            throw new AddonUnavailableException(ex.StatusCode == null ? "AIOStreams couldn't be reached." : $"AIOStreams answered {(int)ex.StatusCode}.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AddonUnavailableException("AIOStreams took too long to answer.");
        }
        finally
        {
            _inflight.TryRemove(url, out _);
        }
    }

    private static async Task<string> FetchAsync(string url)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(Plugin.Settings.AddonTimeoutSeconds, 5, 300)));
        using var response = await Http.GetAsync(url, cts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        byte[] body = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
        return Encoding.UTF8.GetString(body);
    }

    /// <summary>Paths are logged without the config part of the URL, which is in the base, not here.</summary>
    private static string Redact(string path) => path.Length > 120 ? path[..120] + "…" : path;
}

public sealed class AddonNotConfiguredException : Exception
{
    public AddonNotConfiguredException()
        : base("No AIOStreams manifest is set in the plugin settings.")
    {
    }
}

public sealed class AddonUnavailableException : Exception
{
    public AddonUnavailableException(string message)
        : base(message)
    {
    }
}
