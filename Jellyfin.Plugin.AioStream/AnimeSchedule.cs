using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// Anime airing data from AniList for the Stream home: the episodes that aired lately, and for the shows on
/// the page their next episode and how many episodes a season has.
///
/// AniList has no IMDb IDs, which is what most AIOStreams setups use, so titles are matched through
/// arm.haglund.dev: it maps IMDb, Kitsu and MyAnimeList IDs to AniList entries and says which TVDB season each
/// entry is. One AniList entry is one season or one part of a split season, so a season's episode numbers
/// count on across its parts. Matches are kept for a day, AniList answers for half an hour, the latest
/// episodes for ten minutes. Only public show IDs leave the server.
/// </summary>
public sealed class AnimeSchedule
{
    private const string AniListUrl = "https://graphql.anilist.co";
    private const string ArmUrl = "https://arm.haglund.dev/api/v2/";
    private const int LatestDays = 7;
    private const int LatestMax = 30;
    private const int LatestMinPopularity = 1000;   // AniList users with the show on a list: hides the very obscure
    private const int MaxIds = 40;

    private const string MediaFields =
        "fragment F on Media { id status format episodes duration averageScore popularity isAdult " +
        "title { romaji english } startDate { year month day } nextAiringEpisode { episode airingAt } " +
        "coverImage { extraLarge large color } bannerImage }";

    private const string LatestQuery =
        "query($from:Int,$to:Int,$page:Int){ Page(page:$page,perPage:50){ pageInfo{ hasNextPage } " +
        "airingSchedules(airingAt_greater:$from,airingAt_lesser:$to,sort:TIME_DESC){ episode airingAt media{ ...F } } } } " + MediaFields;

    private const string MediaQuery =
        "query($ids:[Int]){ Page(perPage:50){ media(id_in:$ids,type:ANIME){ ...F } } } " + MediaFields;

    private static readonly TimeSpan LinksFor = TimeSpan.FromHours(24);
    private static readonly TimeSpan LinksFailedFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MediaFor = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan LatestFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LatestFailedFor = TimeSpan.FromMinutes(1);

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(10),
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    private readonly ConcurrentDictionary<string, Lookup<IReadOnlyList<Link>>> _links = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, (DateTime At, Media Media)> _media = new();
    private readonly SemaphoreSlim _armGate = new(4, 4);
    private readonly object _latestLock = new();
    private readonly ILogger<AnimeSchedule> _log;
    private Lookup<JsonObject>? _latest;
    private DateTime _lastWarning;

    static AnimeSchedule()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin-AioStream/1.0");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public AnimeSchedule(ILogger<AnimeSchedule> log)
    {
        _log = log;
    }

    /// <summary>
    /// The episodes that aired in the last week, newest first and one per show, with the IMDb ID, season and
    /// episode number to play each by when the show could be matched.
    /// </summary>
    public Task<JsonObject> LatestAsync(CancellationToken ct)
    {
        Lookup<JsonObject> lookup;
        lock (_latestLock)
        {
            if (_latest == null || !_latest.Fresh(LatestFor, LatestFailedFor))
            {
                _latest = new Lookup<JsonObject>(DateTime.UtcNow, FetchLatestAsync());
            }

            lookup = _latest;
        }

        return lookup.Value(ct);
    }

    /// <summary>
    /// For each title ID (an IMDb ID, or kitsu:…, mal:…, anilist:…), its seasons as AniList knows them: episode
    /// count, the next episode and when it airs, score and episode length. IDs that aren't anime are left out.
    /// </summary>
    public async Task<JsonObject> NextAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        var wanted = ids.Select(i => (Given: i, Key: LinkKey(i))).Where(x => x.Key != null).DistinctBy(x => x.Given).Take(MaxIds).ToList();
        var linkTasks = wanted.ToDictionary(x => x.Given, x => LinksAsync(x.Key!));
        await Task.WhenAll(linkTasks.Values).WaitAsync(ct).ConfigureAwait(false);

        var media = await MediaAsync(linkTasks.Values.SelectMany(t => t.Result).Select(l => l.AniList), ct).ConfigureAwait(false);
        var items = new JsonObject();
        foreach (var (given, key) in wanted)
        {
            IReadOnlyList<Link> links = linkTasks[given].Result;
            if (links.Count == 0)
            {
                continue;
            }

            // An IMDb ID is the whole show, numbered by season; the other IDs are one AniList-style entry each.
            List<Season> seasons = key!.StartsWith("imdb:", StringComparison.Ordinal)
                ? Seasons(links, media)
                : links.Where(l => media.ContainsKey(l.AniList)).Take(1).Select(l => Season.Of(null, [(media[l.AniList], 0)])).ToList();
            if (seasons.Count > 0)
            {
                items[given] = new JsonObject { ["seasons"] = new JsonArray(seasons.Select(s => (JsonNode)s.ToJson()).ToArray()) };
            }
        }

        return new JsonObject { ["items"] = items };
    }

    private async Task<(JsonObject Value, bool Ok)> FetchLatestAsync()
    {
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var aired = new List<(Media Media, int Episode, long At)>();
            var seen = new HashSet<int>();
            for (int page = 1; page <= 4; page++)
            {
                JsonObject? data = await AniListAsync(LatestQuery, new JsonObject { ["from"] = now - (LatestDays * 86400), ["to"] = now, ["page"] = page }).ConfigureAwait(false);
                if (data == null)
                {
                    return (new JsonObject { ["items"] = new JsonArray(), ["error"] = "AniList didn't answer." }, false);
                }

                foreach (JsonObject s in (data["Page"]?["airingSchedules"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (s["media"] is not JsonObject m || Int(s["episode"]) is not int ep || Long(s["airingAt"]) is not long at)
                    {
                        continue;
                    }

                    Media found = Remember(m);
                    if (found.Adult || found.Format is not ("TV" or "TV_SHORT" or "ONA") || (found.Popularity ?? 0) < LatestMinPopularity || !seen.Add(found.Id))
                    {
                        continue;
                    }

                    aired.Add((found, ep, at));
                }

                if (aired.Count >= LatestMax || data["Page"]?["pageInfo"]?["hasNextPage"]?.GetValueKind() != JsonValueKind.True)
                {
                    break;
                }
            }

            aired = aired.Take(LatestMax).ToList();

            // Which IMDb show and season each is, then the other parts of that season for the episode number.
            var own = aired.ToDictionary(a => a.Media.Id, a => LinksAsync("anilist:" + a.Media.Id.ToString(CultureInfo.InvariantCulture)));
            await Task.WhenAll(own.Values).ConfigureAwait(false);
            var imdbOf = own.ToDictionary(kv => kv.Key, kv => kv.Value.Result.FirstOrDefault(l => l.AniList == kv.Key)?.Imdb);
            var shows = imdbOf.Values.Where(v => v != null).Distinct().ToDictionary(v => v!, v => LinksAsync("imdb:" + v));
            await Task.WhenAll(shows.Values).ConfigureAwait(false);
            var media = await MediaAsync(shows.Values.SelectMany(t => t.Result).Select(l => l.AniList), CancellationToken.None).ConfigureAwait(false);

            var items = new JsonArray();
            foreach (var (m, ep, at) in aired)
            {
                var item = new JsonObject
                {
                    ["anilist"] = m.Id,
                    ["title"] = m.Title,
                    ["episode"] = ep,
                    ["at"] = at,
                    ["poster"] = m.Poster,
                    ["banner"] = m.Banner,
                    ["color"] = m.Color,
                    ["format"] = m.Format,
                    ["episodes"] = m.Episodes,
                    ["score"] = m.Score,
                };
                if (imdbOf[m.Id] is { } imdb)
                {
                    Season? season = Seasons(shows[imdb].Result, media).FirstOrDefault(s => s.Offsets.ContainsKey(m.Id));
                    if (season?.Number is int n)
                    {
                        item["id"] = imdb;
                        item["season"] = n;
                        item["number"] = ep + season.Offsets[m.Id];
                    }
                }

                items.Add(item);
            }

            return (new JsonObject { ["items"] = items }, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            Warn("couldn't read the latest episodes", ex.Message);
            return (new JsonObject { ["items"] = new JsonArray(), ["error"] = "AniList didn't answer." }, false);
        }
    }

    /// <summary>The seasons of one IMDb show: its TV entries grouped by TVDB season, parts in airing order.</summary>
    private static List<Season> Seasons(IReadOnlyList<Link> links, Dictionary<int, Media> media)
    {
        var seasons = new List<Season>();
        foreach (var group in links.Where(l => l.Season is > 0 && media.ContainsKey(l.AniList)).GroupBy(l => l.Season!.Value).OrderBy(g => g.Key))
        {
            var parts = group.Select(l => media[l.AniList])
                .Where(m => m.Format is "TV" or "TV_SHORT" or "ONA")
                .DistinctBy(m => m.Id)
                .OrderBy(m => m.Start)
                .ThenBy(m => m.Id)
                .ToList();
            if (parts.Count == 0)
            {
                continue;
            }

            var withOffsets = new List<(Media, int)>();
            int offset = 0;
            foreach (Media m in parts)
            {
                withOffsets.Add((m, offset));
                offset += m.Episodes ?? (m.NextEpisode is int next ? next - 1 : 0);
            }

            seasons.Add(Season.Of(group.Key, withOffsets));
        }

        return seasons;
    }

    // ---------------------------------------------------------------- ID matching (arm.haglund.dev)

    /// <summary>"imdb:tt…", "anilist:1", "kitsu:1" or "mal:1" for a title or episode ID, else null.</summary>
    private static string? LinkKey(string id)
    {
        string[] parts = id.Trim().Split(':');
        if (parts.Length >= 1 && parts[0].Length is > 2 and < 16 && parts[0].StartsWith("tt", StringComparison.Ordinal) && parts[0][2..].All(char.IsAsciiDigit))
        {
            return "imdb:" + parts[0];
        }

        if (parts.Length >= 2 && parts[1].Length is > 0 and < 10 && parts[1].All(char.IsAsciiDigit))
        {
            return parts[0].ToLowerInvariant() switch
            {
                "anilist" => "anilist:" + parts[1],
                "kitsu" => "kitsu:" + parts[1],
                "mal" or "myanimelist" => "mal:" + parts[1],
                _ => null,
            };
        }

        return null;
    }

    private Task<IReadOnlyList<Link>> LinksAsync(string key)
    {
        if (_links.TryGetValue(key, out var hit) && hit.Fresh(LinksFor, LinksFailedFor))
        {
            return hit.Value(CancellationToken.None);
        }

        var lookup = new Lookup<IReadOnlyList<Link>>(DateTime.UtcNow, FetchLinksAsync(key));
        _links[key] = lookup;
        if (_links.Count > 5000)
        {
            foreach (var kv in _links.Where(kv => !kv.Value.Fresh(LinksFor, LinksFailedFor)).ToList())
            {
                _links.TryRemove(kv.Key, out _);
            }
        }

        return lookup.Value(CancellationToken.None);
    }

    private async Task<(IReadOnlyList<Link> Value, bool Ok)> FetchLinksAsync(string key)
    {
        int colon = key.IndexOf(':', StringComparison.Ordinal);
        string source = key[..colon], id = Uri.EscapeDataString(key[(colon + 1)..]);
        string url = source == "imdb"
            ? ArmUrl + "imdb?id=" + id
            : ArmUrl + "ids?source=" + (source == "mal" ? "myanimelist" : source) + "&id=" + id;

        await _armGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using HttpResponseMessage res = await Http.GetAsync(url).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                // An ID the service rejects stays rejected; anything else may be passing.
                bool lasting = (int)res.StatusCode is >= 400 and < 500 and not 429;
                return ([], lasting);
            }

            JsonNode? node = JsonNode.Parse(await res.Content.ReadAsStringAsync().ConfigureAwait(false));
            IEnumerable<JsonObject> entries = node switch
            {
                JsonArray a => a.OfType<JsonObject>(),
                JsonObject o => [o],
                _ => [],
            };
            var links = new List<Link>();
            foreach (JsonObject o in entries)
            {
                if (Int(o["anilist"]) is int anilist)
                {
                    links.Add(new Link(anilist, o["imdb"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null, Int(o["thetvdb-season"])));
                }
            }

            return (links, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Warn("couldn't reach arm.haglund.dev to match anime to AniList", ex.Message);
            return ([], false);
        }
        finally
        {
            _armGate.Release();
        }
    }

    // ---------------------------------------------------------------- AniList

    /// <summary>AniList's entries for these IDs: from the cache when recent, else asked for 50 at a time.</summary>
    private async Task<Dictionary<int, Media>> MediaAsync(IEnumerable<int> ids, CancellationToken ct)
    {
        var result = new Dictionary<int, Media>();
        var missing = new List<int>();
        foreach (int id in ids.Distinct())
        {
            if (_media.TryGetValue(id, out var hit) && DateTime.UtcNow - hit.At < MediaFor)
            {
                result[id] = hit.Media;
            }
            else
            {
                missing.Add(id);
            }
        }

        foreach (int[] chunk in missing.Chunk(50))
        {
            JsonObject? data = await AniListAsync(MediaQuery, new JsonObject { ["ids"] = new JsonArray(chunk.Select(i => (JsonNode)i).ToArray()) }).WaitAsync(ct).ConfigureAwait(false);
            foreach (JsonObject m in (data?["Page"]?["media"] as JsonArray ?? []).OfType<JsonObject>())
            {
                Media media = Remember(m);
                result[media.Id] = media;
            }

            // AniList not answering: older answers beat none.
            foreach (int id in chunk.Where(i => !result.ContainsKey(i)))
            {
                if (_media.TryGetValue(id, out var stale))
                {
                    result[id] = stale.Media;
                }
            }
        }

        return result;
    }

    private Media Remember(JsonObject m)
    {
        Media media = Media.Parse(m);
        _media[media.Id] = (DateTime.UtcNow, media);
        if (_media.Count > 20000)
        {
            foreach (var kv in _media.Where(kv => DateTime.UtcNow - kv.Value.At > MediaFor).ToList())
            {
                _media.TryRemove(kv.Key, out _);
            }
        }

        return media;
    }

    private async Task<JsonObject?> AniListAsync(string query, JsonObject variables)
    {
        try
        {
            string body = new JsonObject { ["query"] = query, ["variables"] = variables }.ToJsonString();
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using HttpResponseMessage res = await Http.PostAsync(AniListUrl, content).ConfigureAwait(false);
            string text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                Warn("AniList answered " + ((int)res.StatusCode).ToString(CultureInfo.InvariantCulture), text.Length > 200 ? text[..200] : text);
                return null;
            }

            return JsonNode.Parse(text)?["data"] as JsonObject;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Warn("couldn't reach AniList", ex.Message);
            return null;
        }
    }

    /// <summary>At most one line a minute: the home page asks often, and a service being down isn't news each time.</summary>
    private void Warn(string what, string detail)
    {
        if (DateTime.UtcNow - _lastWarning < TimeSpan.FromMinutes(1))
        {
            return;
        }

        _lastWarning = DateTime.UtcNow;
        _log.LogInformation("AIO Stream: {What} ({Detail})", what, detail);
    }

    private static int? Int(JsonNode? node)
        => node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out int i) ? i : null;

    private static long? Long(JsonNode? node)
        => node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out long l) ? l : null;

    private static string? Text(JsonNode? node)
        => node is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is { Length: > 0 } s ? s : null;

    // ---------------------------------------------------------------- types

    /// <summary>A cached lookup: shared while it runs, then fresh for one span if it worked and a shorter one if not.</summary>
    private sealed class Lookup<T>(DateTime at, Task<(T Value, bool Ok)> task)
    {
        public bool Fresh(TimeSpan good, TimeSpan bad)
            => !task.IsCompleted || DateTime.UtcNow - at < (task.IsCompletedSuccessfully && task.Result.Ok ? good : bad);

        public async Task<T> Value(CancellationToken ct) => (await task.WaitAsync(ct).ConfigureAwait(false)).Value;
    }

    /// <summary>One AniList entry of a show: its IMDb ID and TVDB season when known.</summary>
    private sealed record Link(int AniList, string? Imdb, int? Season);

    private sealed class Media
    {
        public int Id { get; init; }

        public string? Title { get; init; }

        public string? Status { get; init; }

        public string? Format { get; init; }

        public int? Episodes { get; init; }

        public int? Duration { get; init; }

        public int? Score { get; init; }

        public int? Popularity { get; init; }

        public bool Adult { get; init; }

        /// <summary>Start date as yyyymmdd (unknown parts as 99), for ordering the parts of a season.</summary>
        public int Start { get; init; }

        public int? NextEpisode { get; init; }

        public long? NextAt { get; init; }

        public string? Poster { get; init; }

        public string? Banner { get; init; }

        public string? Color { get; init; }

        public static Media Parse(JsonObject m)
        {
            JsonNode? d = m["startDate"];
            int y = Int(d?["year"]) ?? 9999, mo = Int(d?["month"]) ?? 99, day = Int(d?["day"]) ?? 99;
            return new Media
            {
                Id = Int(m["id"]) ?? 0,
                Title = Text(m["title"]?["english"]) ?? Text(m["title"]?["romaji"]),
                Status = Text(m["status"]),
                Format = Text(m["format"]),
                Episodes = Int(m["episodes"]),
                Duration = Int(m["duration"]),
                Score = Int(m["averageScore"]),
                Popularity = Int(m["popularity"]),
                Adult = m["isAdult"]?.GetValueKind() == JsonValueKind.True,
                Start = (y * 10000) + (mo * 100) + day,
                NextEpisode = Int(m["nextAiringEpisode"]?["episode"]),
                NextAt = Long(m["nextAiringEpisode"]?["airingAt"]),
                Poster = Text(m["coverImage"]?["extraLarge"]) ?? Text(m["coverImage"]?["large"]),
                Banner = Text(m["bannerImage"]),
                Color = Text(m["coverImage"]?["color"]) is { } c && c.Length <= 9 && c.StartsWith('#') ? c : null,
            };
        }
    }

    /// <summary>A season of a show, numbered across its parts.</summary>
    private sealed class Season
    {
        public int? Number { get; init; }

        public Dictionary<int, int> Offsets { get; } = [];

        private int? Episodes { get; init; }

        private string? Status { get; init; }

        private int? Score { get; init; }

        private int? Duration { get; init; }

        private string? Format { get; init; }

        private (int Episode, long At)? Next { get; init; }

        public static Season Of(int? number, List<(Media Media, int Offset)> parts)
        {
            Media last = parts[^1].Media;
            var airing = parts.FirstOrDefault(p => p.Media.NextEpisode != null && p.Media.NextAt != null);

            // Described by the part airing now, else the last one that has started (a later part may be announced only).
            Media main = airing.Media ?? parts.LastOrDefault(p => p.Media.Status is not (null or "NOT_YET_RELEASED")).Media ?? last;
            var season = new Season
            {
                Number = number,
                Episodes = parts.All(p => p.Media.Episodes != null) ? parts[^1].Offset + last.Episodes : null,
                Status = main.Status,
                Score = main.Score,
                Duration = main.Duration,
                Format = main.Format,
                Next = airing.Media != null ? (airing.Offset + airing.Media.NextEpisode!.Value, airing.Media.NextAt!.Value) : null,
            };
            foreach (var (m, offset) in parts)
            {
                season.Offsets[m.Id] = offset;
            }

            return season;
        }

        public JsonObject ToJson() => new()
        {
            ["season"] = Number,
            ["episodes"] = Episodes,
            ["status"] = Status,
            ["score"] = Score,
            ["duration"] = Duration,
            ["format"] = Format,
            ["next"] = Next is { } n ? new JsonObject { ["episode"] = n.Episode, ["at"] = n.At } : null,
        };
    }
}
