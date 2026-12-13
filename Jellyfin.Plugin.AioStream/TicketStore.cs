using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.AioStream;

/// <summary>A stream link the page may play, known to the browser only by its random id.</summary>
public sealed class StreamTicket
{
    public required string Id { get; init; }

    /// <summary>The link from AIOStreams (usually its own playback URL, which redirects to the debrid file).</summary>
    public required string Url { get; init; }

    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Filename { get; init; }

    /// <summary>True for subtitle files rather than videos.</summary>
    public bool IsSubtitle { get; init; }

    /// <summary>A subtitle file's language as the addon gave it (e.g. "rus"): how to read text that isn't UTF-8.</summary>
    public string? Lang { get; init; }

    public DateTime LastUsed { get; set; } = DateTime.UtcNow;

    /// <summary>Where the link ends up after redirects (set by <see cref="SourceCache"/>), reused for a while.</summary>
    public string? ResolvedUrl { get; set; }

    public DateTime ResolvedAt { get; set; }

    /// <summary>ffprobe result (normalised JSON), cached for the ticket's life.</summary>
    public string? Probe { get; set; }

    public SemaphoreSlim ProbeLock { get; } = new(1, 1);
}

/// <summary>
/// Hands out tickets for stream links so the browser never sees the AIOStreams or debrid URL.
/// Tickets are 192-bit random ids, which is what lets the playback endpoints be anonymous: a
/// video element (or VLC) can't send Jellyfin's auth header.
/// </summary>
public sealed class TicketStore
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);

    private readonly ConcurrentDictionary<string, StreamTicket> _byId = new();
    private readonly ConcurrentDictionary<string, string> _idByUrl = new();

    public StreamTicket Create(string url, IDictionary<string, string>? headers, string? filename, bool isSubtitle = false, string? lang = null)
    {
        Sweep();
        if (_idByUrl.TryGetValue(url, out string? existing) && _byId.TryGetValue(existing, out StreamTicket? known))
        {
            // An expired one is replaced (its link and probe are stale), as Get would drop it.
            if (DateTime.UtcNow - known.LastUsed <= Lifetime)
            {
                known.LastUsed = DateTime.UtcNow;
                return known;
            }

            _byId.TryRemove(existing, out _);
        }

        var ticket = new StreamTicket
        {
            Id = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('='),
            Url = url,
            Filename = filename,
            IsSubtitle = isSubtitle,
            Lang = lang,
        };
        if (headers != null)
        {
            foreach (var kv in headers)
            {
                ticket.Headers[kv.Key] = kv.Value;
            }
        }

        _byId[ticket.Id] = ticket;
        _idByUrl[url] = ticket.Id;
        return ticket;
    }

    public StreamTicket? Get(string? id)
    {
        if (string.IsNullOrEmpty(id) || !_byId.TryGetValue(id, out StreamTicket? ticket))
        {
            return null;
        }

        if (DateTime.UtcNow - ticket.LastUsed > Lifetime)
        {
            _byId.TryRemove(id, out _);
            _idByUrl.TryRemove(ticket.Url, out _);
            return null;
        }

        ticket.LastUsed = DateTime.UtcNow;
        return ticket;
    }

    public static void AddHeaders(HttpRequestMessage request, IDictionary<string, string> headers)
    {
        foreach (var kv in headers)
        {
            request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }
    }

    public static bool IsHttp(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
           && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private void Sweep()
    {
        if (_byId.Count < 500)
        {
            return;
        }

        DateTime cutoff = DateTime.UtcNow - Lifetime;
        foreach (var kv in _byId.Where(kv => kv.Value.LastUsed < cutoff).ToList())
        {
            _byId.TryRemove(kv.Key, out _);
            _idByUrl.TryRemove(kv.Value.Url, out _);
        }
    }

    /// <summary>Status code of an HttpRequestException, for callers deciding whether to re-resolve.</summary>
    public static bool IsClientError(HttpStatusCode? code) => code is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError;
}
