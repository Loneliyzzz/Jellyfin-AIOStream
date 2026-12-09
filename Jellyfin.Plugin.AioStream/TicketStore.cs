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

    public DateTime LastUsed { get; set; } = DateTime.UtcNow;

    /// <summary>Where the link ends up after redirects, reused for a while so seeking doesn't re-resolve.</summary>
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

    private static readonly HttpClient NoRedirect = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(60),
    };

    private readonly ConcurrentDictionary<string, StreamTicket> _byId = new();
    private readonly ConcurrentDictionary<string, string> _idByUrl = new();

    public StreamTicket Create(string url, IDictionary<string, string>? headers, string? filename, bool isSubtitle = false)
    {
        Sweep();
        if (_idByUrl.TryGetValue(url, out string? existing) && _byId.TryGetValue(existing, out StreamTicket? known))
        {
            known.LastUsed = DateTime.UtcNow;
            return known;
        }

        var ticket = new StreamTicket
        {
            Id = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('='),
            Url = url,
            Filename = filename,
            IsSubtitle = isSubtitle,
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

    /// <summary>
    /// Follows the link's redirects once and remembers where it ends (debrid CDN links stay valid for
    /// hours), so every range request and ffmpeg restart doesn't go back through AIOStreams.
    /// </summary>
    public static async Task<string> ResolveAsync(StreamTicket ticket, bool force, CancellationToken ct)
    {
        if (!force && ticket.ResolvedUrl != null && DateTime.UtcNow - ticket.ResolvedAt < TimeSpan.FromMinutes(45))
        {
            return ticket.ResolvedUrl;
        }

        string url = ticket.Url;
        for (int hop = 0; hop < 8; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            AddHeaders(request, ticket.Headers);
            using var response = await NoRedirect.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is >= 300 and < 400 && response.Headers.Location != null)
            {
                Uri next = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(new Uri(url), response.Headers.Location);
                if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                {
                    break;
                }

                url = next.AbsoluteUri;
                continue;
            }

            if (status >= 400)
            {
                throw new HttpRequestException($"The stream link answered {status}.", null, response.StatusCode);
            }

            break;
        }

        ticket.ResolvedUrl = url;
        ticket.ResolvedAt = DateTime.UtcNow;
        return url;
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
