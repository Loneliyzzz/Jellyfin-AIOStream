using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// Anime airing data from AniList for the Stream page: the episodes that aired lately, for the shows on the
/// page their next episode and how many episodes a season has, and the other seasons of a show whose
/// metadata lists each season as its own title.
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
    private const string AniSkipUrl = "https://api.aniskip.com/v2/skip-times/";
    private const string TvMazeUrl = "https://api.tvmaze.com/";
    private const int LatestDays = 7;
    private const int LatestMax = 30;
    private const int LatestMinPopularity = 1000;   // AniList users with the show on a list: hides the very obscure
    private const int MaxIds = 40;

    private const string MediaFields =
        "fragment F on Media { id idMal status format episodes duration averageScore popularity isAdult " +
        "title { romaji english } startDate { year month day } nextAiringEpisode { episode airingAt } " +
        "coverImage { extraLarge large color } bannerImage }";

    private const string LatestQuery =
        "query($from:Int,$to:Int,$page:Int){ Page(page:$page,perPage:50){ pageInfo{ hasNextPage } " +
        "airingSchedules(airingAt_greater:$from,airingAt_lesser:$to,sort:TIME_DESC){ episode airingAt media{ ...F } } } } " + MediaFields;

    private const string MediaQuery =
        "query($ids:[Int]){ Page(perPage:50){ media(id_in:$ids,type:ANIME){ ...F } } } " + MediaFields;

    private const string ByMalQuery =
        "query($ids:[Int]){ Page(perPage:50){ media(idMal_in:$ids,type:ANIME){ ...F } } } " + MediaFields;

    // The latest airings of a season's entries, newest first: the episodes the metadata may not list yet.
    private const string AiredQuery =
        "query($ids:[Int],$now:Int){ Page(perPage:50){ airingSchedules(mediaId_in:$ids,airingAt_lesser:$now,sort:TIME_DESC){ mediaId episode airingAt } } }";

    // A show's seasons are AniList entries linked as prequel and sequel. Each ask follows two links, so a
    // long chain (Attack on Titan has eight) takes a few asks; a whole franchise is then kept for every entry.
    private const string RelationFields =
        "fragment R on Media { id idMal type format status episodes title { romaji english } startDate { year month day } }";

    private const string RelationsQuery =
        "query($ids:[Int]){ Page(perPage:50){ media(id_in:$ids,type:ANIME){ ...R relations { edges { relationType node { ...R " +
        "relations { edges { relationType node { id type } } } } } } } } } " + RelationFields;

    private const int FranchiseMaxEntries = 60;
    private const int FranchiseMaxAsks = 6;

    private static readonly TimeSpan FranchiseFor = TimeSpan.FromHours(12);
    private static readonly TimeSpan FranchiseFailedFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LinksFor = TimeSpan.FromHours(24);
    private static readonly TimeSpan LinksFailedFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MediaFor = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan LatestFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LatestFailedFor = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AiredFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AiredFailedFor = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ImdbPlaceWait = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan SkipTimesFor = TimeSpan.FromHours(3);
    private static readonly TimeSpan DetailsFor = TimeSpan.FromHours(6);
    private static readonly TimeSpan DetailsFailedFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ThreadsFor = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan GuideFor = TimeSpan.FromHours(6);
    private static readonly TimeSpan GuideFailedFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CommentsFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CommentsFailedFor = TimeSpan.FromMinutes(2);

    // AniList's forum has a thread per episode ("[Spoilers] Title - Episode 10 Discussion") in Release Discussion (category 5).
    private const int ThreadPagesMax = 4;
    private const int CommentPagesMax = 2;

    private const string ThreadsQuery =
        "query($media:Int,$page:Int){ Page(page:$page,perPage:50){ pageInfo{ hasNextPage } " +
        "threads(mediaCategoryId:$media,categoryId:5,sort:CREATED_AT_DESC){ id title replyCount } } }";

    // Only top-level comments: replies come back as their IDs alone, so the page links to them on AniList.
    private const string CommentsQuery =
        "query($thread:Int,$page:Int){ Page(page:$page,perPage:50){ pageInfo{ hasNextPage } " +
        "threadComments(threadId:$thread){ id likeCount createdAt comment(asHtml:true) user{ name avatar{ medium } } childComments } } }";

    // What the watch page shows under an episode about its anime. Spoilers are dropped from the synopsis.
    private const string DetailsQuery =
        "query($id:Int){ Media(id:$id,type:ANIME){ id idMal title { romaji english } genres description(asHtml:false) format status " +
        "episodes averageScore duration season seasonYear startDate { year month day } endDate { year month day } countryOfOrigin isAdult " +
        "studios(isMain:true){ nodes { name } } trailer { id site } coverImage { extraLarge large } } }";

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
    private readonly ConcurrentDictionary<int, Lookup<IReadOnlyList<Entry>>> _franchises = new();
    private readonly ConcurrentDictionary<string, Lookup<IReadOnlyList<(int Media, int Episode, long At)>>> _aired = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTime At, JsonArray Parts)> _skipTimes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, Lookup<JsonObject?>> _details = new();
    private readonly ConcurrentDictionary<int, Lookup<Dictionary<int, (int Id, string Title, int Replies)>>> _threads = new();
    private readonly ConcurrentDictionary<int, Lookup<JsonObject?>> _comments = new();
    private readonly ConcurrentDictionary<string, Lookup<JsonArray?>> _guides = new(StringComparer.Ordinal);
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

    /// <summary>
    /// The seasons of the anime a title ID is one season of, as IDs of the same kind (mal:…, kitsu:…, anilist:…
    /// or IMDb), oldest first: for metadata with one title per season, as MyAnimeList and Kitsu have. Each
    /// has a short label: what its title adds to the first season's ("Season 2", "Final Season Part 2").
    /// TV seasons only; films, specials and seasons not out yet are left out.
    ///
    /// An IMDb ID is a whole show, so its seasons all share it: with <paramref name="asKind"/> (the kind of ID
    /// the user's other anime have) they come back as IDs of that kind instead, and <paramref name="season"/>
    /// says which of them the IMDb title was opened at.
    /// </summary>
    public async Task<JsonObject> RelatedAsync(string id, string? asKind, int? season, CancellationToken ct)
    {
        var items = new JsonArray();
        var result = new JsonObject { ["items"] = items };
        string given = id.Trim();
        string? key = LinkKey(given);
        if (key == null)
        {
            return result;
        }

        // The IDs go back written as the addon writes them ("mal:1" or "myanimelist:1").
        string scheme = key[..key.IndexOf(':', StringComparison.Ordinal)];
        string prefix = given.Split(':')[0];
        string self = scheme == "imdb" ? prefix : prefix + ":" + key[(scheme.Length + 1)..];

        int? start;
        if (scheme == "anilist")
        {
            start = int.Parse(key[(scheme.Length + 1)..], CultureInfo.InvariantCulture);
        }
        else
        {
            IReadOnlyList<Link> links = await LinksAsync(key, forSeasons: true).WaitAsync(ct).ConfigureAwait(false);
            if (_links.TryGetValue(key, out var match) && !match.Ok)
            {
                result["retryAfter"] = (int)FranchiseFailedFor.TotalSeconds;
            }

            // An IMDb show starts from the season asked for, else its first TV season (not specials, season 0).
            start = links.Where(l => season is > 0 && l.Season == season).Select(l => (int?)l.AniList).FirstOrDefault()
                ?? links.OrderBy(l => l.Season is int s ? (s > 0 ? s : int.MaxValue) : int.MaxValue - 1).Select(l => (int?)l.AniList).FirstOrDefault();
        }

        if (scheme == "imdb" && LinkKey((asKind ?? string.Empty).Trim() + ":1") is { } wanted && !wanted.StartsWith("imdb:", StringComparison.Ordinal))
        {
            scheme = wanted[..wanted.IndexOf(':', StringComparison.Ordinal)];
            prefix = asKind!.Trim();
        }

        if (start is not int first)
        {
            return result;
        }

        IReadOnlyList<Entry> franchise = await FranchiseAsync(first).WaitAsync(ct).ConfigureAwait(false);
        if (_franchises.TryGetValue(first, out var lookup) && !lookup.Ok)
        {
            result["retryAfter"] = (int)FranchiseFailedFor.TotalSeconds;
        }
        // One-episode web specials linked as sequels (One Piece has some) aren't seasons.
        List<Entry> seasons = franchise
            .Where(e => e.Id == first || (e.Format is "TV" or "TV_SHORT" or "ONA" && e.Status is not (null or "NOT_YET_RELEASED") && e.Episodes is not 1))
            .OrderBy(e => e.Start)
            .ThenBy(e => e.Id)
            .ToList();
        if (seasons.Count < 2)
        {
            return result;
        }

        // Kitsu and IMDb IDs come from arm.haglund.dev; AniList has the MyAnimeList ones itself.
        var arm = new Dictionary<int, Link?>();
        if (scheme is "kitsu" or "imdb")
        {
            var tasks = seasons.ToDictionary(e => e.Id, e => LinksAsync("anilist:" + e.Id.ToString(CultureInfo.InvariantCulture), forSeasons: true));
            await Task.WhenAll(tasks.Values).WaitAsync(ct).ConfigureAwait(false);
            foreach (var (aniList, task) in tasks)
            {
                arm[aniList] = task.Result.FirstOrDefault(l => l.AniList == aniList);
                if (_links.TryGetValue("anilist:" + aniList.ToString(CultureInfo.InvariantCulture), out var mapping) && !mapping.Ok)
                {
                    result["retryAfter"] = (int)FranchiseFailedFor.TotalSeconds;
                }
            }
        }

        // The requested title already has a usable ID. Do not lose it when
        // the reverse mapping is missing, unless converting to another scheme.
        string? IdOf(Entry e) => e.Id == first && key.StartsWith(scheme + ":", StringComparison.Ordinal) ? self : scheme switch
        {
            "anilist" => prefix + ":" + e.Id.ToString(CultureInfo.InvariantCulture),
            "mal" => e.Mal is int mal ? prefix + ":" + mal.ToString(CultureInfo.InvariantCulture) : null,
            "kitsu" => arm.GetValueOrDefault(e.Id)?.Kitsu is int kitsu ? prefix + ":" + kitsu.ToString(CultureInfo.InvariantCulture) : null,
            _ => arm.GetValueOrDefault(e.Id)?.Imdb,
        };

        // One per ID: an IMDb show is all its seasons at once.
        var list = new List<(string Id, Entry Entry)>();
        foreach (Entry e in seasons)
        {
            if (IdOf(e) is { } sid && !list.Exists(x => x.Id == sid))
            {
                list.Add((sid, e));
            }
        }

        if (list.Count < 2)
        {
            return result;
        }

        bool english = list.All(x => x.Entry.English != null);
        string TitleOf(Entry e) => (english ? e.English : e.Romaji ?? e.English) ?? string.Empty;
        string firstTitle = TitleOf(list[0].Entry);
        for (int i = 0; i < list.Count; i++)
        {
            var (sid, e) = list[i];
            string title = TitleOf(e);
            items.Add(new JsonObject
            {
                ["id"] = sid,
                ["anilist"] = e.Id,
                ["title"] = title,
                ["label"] = SeasonLabel(title, firstTitle, i),
                ["year"] = e.Year,
                ["episodes"] = e.Episodes,
                ["format"] = e.Format,
                ["status"] = e.Status,
                ["current"] = string.Equals(sid, self, StringComparison.OrdinalIgnoreCase) || e.Id == first,
            });
        }

        return result;
    }

    /// <summary>An AniList entry's MyAnimeList, Kitsu and IMDb IDs, and which TVDB season it is of the IMDb show.</summary>
    public async Task<JsonObject> FindAsync(int anilist, CancellationToken ct)
    {
        IReadOnlyList<Link> links = await LinksAsync("anilist:" + anilist.ToString(CultureInfo.InvariantCulture)).WaitAsync(ct).ConfigureAwait(false);
        Link? own = links.FirstOrDefault(l => l.AniList == anilist);
        int? mal = own?.Mal;
        if (mal == null && (await MediaAsync([anilist], ct).ConfigureAwait(false)).TryGetValue(anilist, out Media? media))
        {
            mal = media.Mal;
        }

        return new JsonObject
        {
            ["anilist"] = anilist,
            ["mal"] = mal,
            ["kitsu"] = own?.Kitsu,
            ["imdb"] = own?.Imdb,
            ["season"] = own?.Season is int s and > 0 ? (int?)s : null,
        };
    }

    /// <summary>
    /// The episodes of a title that have aired by AniList's broadcast schedule, newest first, numbered as the
    /// title numbers them: for a MyAnimeList, Kitsu or AniList ID its own episodes; for an IMDb show those of
    /// the season airing now (else its last), counted across that season's parts. The page adds the ones the
    /// metadata doesn't list yet. With the next episode and when it airs.
    /// </summary>
    public async Task<JsonObject> AiredAsync(string id, CancellationToken ct)
    {
        var episodes = new JsonArray();
        var result = new JsonObject { ["episodes"] = episodes };
        string? key = LinkKey(id);
        if (key == null)
        {
            return result;
        }

        IReadOnlyList<Link> links = await LinksAsync(key).WaitAsync(ct).ConfigureAwait(false);
        Dictionary<int, Media> media = await MediaAsync(links.Select(l => l.AniList), ct).ConfigureAwait(false);
        Season? season;
        Link? self = null;
        if (key.StartsWith("imdb:", StringComparison.Ordinal))
        {
            List<Season> seasons = Seasons(links, media);
            season = seasons.LastOrDefault(s => s.Next != null) ?? seasons.LastOrDefault();
        }
        else
        {
            self = links.FirstOrDefault(l => media.ContainsKey(l.AniList));
            season = self is null ? null : Season.Of(null, [(media[self.AniList], 0)]);
        }

        if (season == null)
        {
            return result;
        }

        // Where the title sits in its IMDb show, alongside: the page borrows episode details from there.
        Task<JsonObject?> place = self?.Imdb is { } imdb ? ImdbPlaceAsync(imdb, self.AniList) : Task.FromResult<JsonObject?>(null);
        IReadOnlyList<(int Media, int Episode, long At)> aired = await AiredScheduleAsync(season.Offsets.Keys).WaitAsync(ct).ConfigureAwait(false);
        foreach (var (m, ep, at) in aired)
        {
            if (season.Offsets.TryGetValue(m, out int offset))
            {
                episodes.Add(new JsonObject { ["episode"] = ep + offset, ["at"] = at });
            }
        }

        result["season"] = season.Number;

        // A title that is one season of a show numbers its episodes as season 1: which season of the show it is
        // (TVDB's, as Jellyfin's libraries number it), for the page's labels and what it reports to Jellyfin.
        result["showSeason"] = self?.Season is int own and > 0 ? own : null;
        result["next"] = season.Next is { } n ? new JsonObject { ["episode"] = n.Episode, ["at"] = n.At } : null;

        // For the page's "premieres …", subscriptions, and ending them when the season is over. The episode
        // count is "count": "episodes" is the list of aired ones above.
        result["status"] = season.Status;
        result["count"] = season.Episodes;
        result["start"] = StartJson(season.Start);

        // Not worth holding the aired episodes up for: the page waits only so long for this answer.
        try
        {
            result["imdb"] = await place.WaitAsync(ImdbPlaceWait, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }

        return result;
    }

    /// <summary>A yyyymmdd start (unknown parts as 99) as { year, month, day }, the unknown ones null; null with no year.</summary>
    private static JsonObject? StartJson(int start)
    {
        int year = start / 10000, month = start / 100 % 100, day = start % 100;
        return year is > 0 and < 9999
            ? new JsonObject { ["year"] = year, ["month"] = month is >= 1 and <= 12 ? month : null, ["day"] = day is >= 1 and <= 31 ? day : null }
            : null;
    }

    /// <summary>
    /// An AniList entry's season of its IMDb show, and the episodes before it in that season (a second part of a
    /// season goes on from the first): { id, season, offset }, or null when the show's seasons don't include it.
    /// </summary>
    private async Task<JsonObject?> ImdbPlaceAsync(string imdb, int aniList)
    {
        IReadOnlyList<Link> show = await LinksAsync("imdb:" + imdb).ConfigureAwait(false);
        Dictionary<int, Media> media = await MediaAsync(show.Select(l => l.AniList), CancellationToken.None).ConfigureAwait(false);
        Season? season = Seasons(show, media).FirstOrDefault(s => s.Offsets.ContainsKey(aniList));
        return season?.Number is int number
            ? new JsonObject { ["id"] = imdb, ["season"] = number, ["offset"] = season.Offsets[aniList] }
            : null;
    }

    /// <summary>
    /// An episode's opening and ending from AniSkip (submitted by viewers, by MyAnimeList ID and episode):
    /// { parts: [{ type: "op" or "ed", start, end }] } in seconds. A MyAnimeList, Kitsu or AniList episode ID
    /// ("kitsu:1:5") is numbered as that entry numbers it; an IMDb one ("tt…:2:5") by the part of that season
    /// the episode falls in. Only times taken from a file of about <paramref name="length"/> seconds come back:
    /// another cut of the episode (a recap, a longer intro) is timed differently.
    /// </summary>
    public async Task<JsonObject> SkipTimesAsync(string id, double length, CancellationToken ct)
    {
        var found = new JsonArray();
        var result = new JsonObject { ["parts"] = found };
        if (!(length is > 0 and < 86_400) || await EpisodeEntryAsync(id, ct).ConfigureAwait(false) is not { Mal: int malId } entry)
        {
            return result;
        }

        int episode = entry.Episode;

        string cacheKey = malId + "/" + episode + "/" + Math.Round(length).ToString(CultureInfo.InvariantCulture);
        if (_skipTimes.TryGetValue(cacheKey, out var hit) && DateTime.UtcNow - hit.At < SkipTimesFor)
        {
            result["parts"] = hit.Parts.DeepClone();
            return result;
        }

        string url = AniSkipUrl + malId.ToString(CultureInfo.InvariantCulture) + "/" + episode.ToString(CultureInfo.InvariantCulture)
            + "?types=op&types=ed&episodeLength=" + length.ToString("0.###", CultureInfo.InvariantCulture);
        try
        {
            using HttpResponseMessage res = await Http.GetAsync(url, ct).ConfigureAwait(false);

            // 404: none submitted for this episode (at this length).
            if (!res.IsSuccessStatusCode && res.StatusCode != HttpStatusCode.NotFound)
            {
                return result;
            }

            if (res.IsSuccessStatusCode)
            {
                JsonNode? node = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                foreach (JsonObject r in (node?["results"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    string? type = Text(r["skipType"]);
                    if (type is "op" or "ed"
                        && r["interval"]?["startTime"] is JsonValue a && a.TryGetValue(out double start)
                        && r["interval"]?["endTime"] is JsonValue b && b.TryGetValue(out double end)
                        && start >= 0 && end > start)
                    {
                        found.Add(new JsonObject { ["type"] = type, ["start"] = start, ["end"] = end });
                    }
                }
            }

            if (_skipTimes.Count > 5000)
            {
                foreach (var kv in _skipTimes.Where(kv => DateTime.UtcNow - kv.Value.At >= SkipTimesFor).ToList())
                {
                    _skipTimes.TryRemove(kv.Key, out _);
                }
            }

            _skipTimes[cacheKey] = (DateTime.UtcNow, (JsonArray)found.DeepClone());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Warn("couldn't reach AniSkip for openings and endings", ex.Message);
        }

        return result;
    }

    /// <summary>
    /// The AniList entry an episode ID belongs to, with its MyAnimeList ID and the episode as that entry numbers it:
    /// a MyAnimeList, Kitsu or AniList ID ("kitsu:1:5") is its own entry; an IMDb one ("tt…:2:5") is the part of
    /// that season the episode falls in. Null when it can't be matched.
    /// </summary>
    public async Task<(int AniList, int? Mal, int Episode)?> EpisodeEntryAsync(string id, CancellationToken ct)
    {
        string? key = LinkKey(id);
        string[] parts = id.Trim().Split(':');
        bool imdb = key?.StartsWith("imdb:", StringComparison.Ordinal) == true;
        int episode = parts.Length >= 3 && int.TryParse(parts[^1], NumberStyles.None, CultureInfo.InvariantCulture, out int e) ? e : imdb ? 0 : 1;
        if (key == null || episode <= 0)
        {
            return null;
        }

        IReadOnlyList<Link> links = await LinksAsync(key).WaitAsync(ct).ConfigureAwait(false);
        Dictionary<int, Media> media = await MediaAsync(links.Select(l => l.AniList), ct).ConfigureAwait(false);
        if (!imdb)
        {
            Link? self = links.FirstOrDefault(l => media.ContainsKey(l.AniList));
            int? ownMal = key.StartsWith("mal:", StringComparison.Ordinal) ? int.Parse(key[4..], NumberStyles.None, CultureInfo.InvariantCulture) : null;
            return self is null
                ? ownMal is int m ? (0, m, episode) : null
                : (self.AniList, ownMal ?? media[self.AniList].Mal ?? self.Mal, episode);
        }

        if (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int number)
            && Seasons(links, media).FirstOrDefault(s => s.Number == number) is { } season
            && season.Offsets.Where(o => o.Value < episode).OrderByDescending(o => o.Value).Select(o => (int?)o.Key).FirstOrDefault() is int part)
        {
            return (part, media[part].Mal, episode - season.Offsets[part]);
        }

        return null;
    }

    /// <summary>
    /// About the anime an episode belongs to, from AniList (see <see cref="EpisodeEntryAsync"/> for which entry):
    /// { anilist, mal, title, romaji, genres, description, format, status, episodes, score, duration, season,
    /// seasonYear, start, end, country, adult, studios, trailer (a YouTube ID), poster }, or {} when not matched.
    /// </summary>
    public async Task<JsonObject> DetailsAsync(string id, CancellationToken ct)
    {
        if (await EpisodeEntryAsync(id, ct).ConfigureAwait(false) is not { AniList: > 0 } entry)
        {
            return [];
        }

        if (!_details.TryGetValue(entry.AniList, out var lookup) || !lookup.Fresh(DetailsFor, DetailsFailedFor))
        {
            lookup = new Lookup<JsonObject?>(DateTime.UtcNow, FetchDetailsAsync(entry.AniList));
            _details[entry.AniList] = lookup;
            if (_details.Count > 2000)
            {
                foreach (var kv in _details.Where(kv => !kv.Value.Fresh(DetailsFor, DetailsFailedFor)).ToList())
                {
                    _details.TryRemove(kv.Key, out _);
                }
            }
        }

        JsonObject? found = await lookup.Value(ct).ConfigureAwait(false);
        return found?.DeepClone() as JsonObject ?? [];
    }

    private async Task<(JsonObject? Value, bool Ok)> FetchDetailsAsync(int aniList)
    {
        JsonObject? data = await AniListAsync(DetailsQuery, new JsonObject { ["id"] = aniList }).ConfigureAwait(false);
        if (data?["Media"] is not JsonObject m)
        {
            return (null, false);
        }

        JsonObject? Date(JsonNode? d) => Int(d?["year"]) is int y ? new JsonObject { ["year"] = y, ["month"] = Int(d?["month"]), ["day"] = Int(d?["day"]) } : null;
        string? trailer = Text(m["trailer"]?["site"]) == "youtube" && Text(m["trailer"]?["id"]) is { } t && Regex.IsMatch(t, "^[\\w-]{6,20}$") ? t : null;
        return (new JsonObject
        {
            ["anilist"] = Int(m["id"]),
            ["mal"] = Int(m["idMal"]),
            ["title"] = Text(m["title"]?["english"]) ?? Text(m["title"]?["romaji"]),
            ["romaji"] = Text(m["title"]?["romaji"]),
            ["genres"] = new JsonArray((m["genres"] as JsonArray ?? []).Select(g => (JsonNode?)Text(g)).Where(g => g != null).ToArray()),
            ["description"] = PlainText(Text(m["description"])),
            ["format"] = Text(m["format"]),
            ["status"] = Text(m["status"]),
            ["episodes"] = Int(m["episodes"]),
            ["score"] = Int(m["averageScore"]),
            ["duration"] = Int(m["duration"]),
            ["season"] = Text(m["season"]),
            ["seasonYear"] = Int(m["seasonYear"]),
            ["start"] = Date(m["startDate"]),
            ["end"] = Date(m["endDate"]),
            ["country"] = Text(m["countryOfOrigin"]),
            ["adult"] = m["isAdult"]?.GetValueKind() == JsonValueKind.True,
            ["studios"] = new JsonArray((m["studios"]?["nodes"] as JsonArray ?? []).Select(s => (JsonNode?)Text(s?["name"])).Where(s => s != null).ToArray()),
            ["trailer"] = trailer,
            ["poster"] = Text(m["coverImage"]?["extraLarge"]) ?? Text(m["coverImage"]?["large"]),
        }, true);
    }

    /// <summary>
    /// Other people's comments on an episode, from its discussion thread on AniList's forum: { thread: { id, title,
    /// replies }, comments: [{ id, user, avatar, at, likes, html, replies }] }, or {} without a thread. Up to
    /// <see cref="CommentPagesMax"/> pages of 50 top-level comments; html is AniList's, for the page to clean.
    /// </summary>
    public async Task<JsonObject> CommentsAsync(string id, CancellationToken ct)
    {
        if (await EpisodeEntryAsync(id, ct).ConfigureAwait(false) is not { AniList: > 0 } entry)
        {
            return [];
        }

        var threads = Cached(_threads, entry.AniList, ThreadsFor, CommentsFailedFor, () => FetchThreadsAsync(entry.AniList));
        if (!(await threads.Value(ct).ConfigureAwait(false)).TryGetValue(entry.Episode, out var thread))
        {
            return [];
        }

        JsonObject? comments = await Cached(_comments, thread.Id, CommentsFor, CommentsFailedFor, () => FetchCommentsAsync(thread.Id)).Value(ct).ConfigureAwait(false);
        return new JsonObject
        {
            ["thread"] = new JsonObject { ["id"] = thread.Id, ["title"] = thread.Title, ["replies"] = thread.Replies },
            ["comments"] = comments?["comments"]?.DeepClone() ?? new JsonArray(),
        };
    }

    private static Lookup<T> Cached<T>(ConcurrentDictionary<int, Lookup<T>> cache, int key, TimeSpan good, TimeSpan bad, Func<Task<(T Value, bool Ok)>> fetch)
    {
        if (cache.TryGetValue(key, out var hit) && hit.Fresh(good, bad))
        {
            return hit;
        }

        var lookup = new Lookup<T>(DateTime.UtcNow, fetch());
        cache[key] = lookup;
        if (cache.Count > 2000)
        {
            foreach (var kv in cache.Where(kv => !kv.Value.Fresh(good, bad)).ToList())
            {
                cache.TryRemove(kv.Key, out _);
            }
        }

        return lookup;
    }

    /// <summary>
    /// An AniList entry's episode discussion threads by episode number, the busiest when there are two. Newest first,
    /// so a show with hundreds (One Piece) has only its latest <see cref="ThreadPagesMax"/> × 50 episodes here.
    /// </summary>
    private async Task<(Dictionary<int, (int Id, string Title, int Replies)> Value, bool Ok)> FetchThreadsAsync(int aniList)
    {
        var found = new Dictionary<int, (int Id, string Title, int Replies)>();
        for (int page = 1; page <= ThreadPagesMax; page++)
        {
            JsonObject? data = await AniListAsync(ThreadsQuery, new JsonObject { ["media"] = aniList, ["page"] = page }).ConfigureAwait(false);
            if (data?["Page"] is not JsonObject p)
            {
                return (found, page > 1);
            }

            foreach (JsonObject t in (p["threads"] as JsonArray ?? []).OfType<JsonObject>())
            {
                string title = Text(t["title"]) ?? string.Empty;
                Match m = Regex.Match(title, "\\bEpisode\\s+0*(\\d{1,4})(?!\\d)", RegexOptions.IgnoreCase);
                if (Int(t["id"]) is int threadId && m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int episode))
                {
                    int replies = Int(t["replyCount"]) ?? 0;
                    if (!found.TryGetValue(episode, out var had) || replies > had.Replies)
                    {
                        found[episode] = (threadId, title.Trim(), replies);
                    }
                }
            }

            if (p["pageInfo"]?["hasNextPage"]?.GetValueKind() != JsonValueKind.True)
            {
                break;
            }
        }

        return (found, true);
    }

    private async Task<(JsonObject? Value, bool Ok)> FetchCommentsAsync(int threadId)
    {
        var comments = new JsonArray();
        for (int page = 1; page <= CommentPagesMax; page++)
        {
            JsonObject? data = await AniListAsync(CommentsQuery, new JsonObject { ["thread"] = threadId, ["page"] = page }).ConfigureAwait(false);
            if (data?["Page"] is not JsonObject p)
            {
                if (page == 1)
                {
                    return (null, false);
                }

                break;
            }

            foreach (JsonObject c in (p["threadComments"] as JsonArray ?? []).OfType<JsonObject>())
            {
                comments.Add(new JsonObject
                {
                    ["id"] = Int(c["id"]),
                    ["user"] = Text(c["user"]?["name"]),
                    ["avatar"] = Text(c["user"]?["avatar"]?["medium"]),
                    ["at"] = Long(c["createdAt"]),
                    ["likes"] = Int(c["likeCount"]) ?? 0,
                    ["html"] = Text(c["comment"]),
                    ["replies"] = CountReplies(c["childComments"]),
                });
            }

            if (p["pageInfo"]?["hasNextPage"]?.GetValueKind() != JsonValueKind.True)
            {
                break;
            }
        }

        return (new JsonObject { ["comments"] = comments }, true);
    }

    private static int CountReplies(JsonNode? children)
        => children is JsonArray list ? list.Sum(c => 1 + CountReplies(c?["childComments"])) : 0;

    /// <summary>
    /// A title's episodes from TVmaze, for those its metadata has no details of (a season that is new or airing):
    /// { episodes: [{ season, number, at, title, overview, thumb }] } of the TVDB season the title is (for an IMDb
    /// title, <paramref name="season"/>), found by the show's TVDB ID, else its IMDb ID. The page matches them by
    /// air date, as the numbering can differ. {} when there's no match.
    /// </summary>
    public async Task<JsonObject> EpisodeGuideAsync(string id, int? season, CancellationToken ct)
    {
        string? key = LinkKey(id);
        if (key == null)
        {
            return [];
        }

        IReadOnlyList<Link> links = await LinksAsync(key).WaitAsync(ct).ConfigureAwait(false);
        bool imdb = key.StartsWith("imdb:", StringComparison.Ordinal);
        Link? self = imdb ? links.FirstOrDefault(l => l.Tvdb != null && (season == null || l.Season == season)) ?? links.FirstOrDefault(l => l.Tvdb != null) : links.FirstOrDefault();
        int? wanted = imdb ? season : self?.Season;
        string? lookup = self?.Tvdb is int tvdb ? "thetvdb=" + tvdb.ToString(CultureInfo.InvariantCulture)
            : (imdb ? key[5..] : self?.Imdb) is { } tt ? "imdb=" + Uri.EscapeDataString(tt) : null;
        if (lookup == null)
        {
            return [];
        }

        if (!_guides.TryGetValue(lookup, out var cached) || !cached.Fresh(GuideFor, GuideFailedFor))
        {
            cached = new Lookup<JsonArray?>(DateTime.UtcNow, FetchGuideAsync(lookup));
            _guides[lookup] = cached;
            if (_guides.Count > 2000)
            {
                foreach (var kv in _guides.Where(kv => !kv.Value.Fresh(GuideFor, GuideFailedFor)).ToList())
                {
                    _guides.TryRemove(kv.Key, out _);
                }
            }
        }

        JsonArray? all = await cached.Value(ct).ConfigureAwait(false);
        if (all == null)
        {
            return [];
        }

        return new JsonObject
        {
            ["episodes"] = new JsonArray(all.Where(e => wanted == null || Int(e?["season"]) == wanted).Select(e => e!.DeepClone()).ToArray()),
        };
    }

    private async Task<(JsonArray? Value, bool Ok)> FetchGuideAsync(string lookup)
    {
        try
        {
            using HttpResponseMessage found = await Http.GetAsync(TvMazeUrl + "lookup/shows?" + lookup).ConfigureAwait(false);
            if (!found.IsSuccessStatusCode)
            {
                // Not on TVmaze (404) stays so for a while; anything else may be passing.
                return (null, found.StatusCode == HttpStatusCode.NotFound);
            }

            int? show = Int(JsonNode.Parse(await found.Content.ReadAsStringAsync().ConfigureAwait(false))?["id"]);
            if (show == null)
            {
                return (null, true);
            }

            using HttpResponseMessage res = await Http.GetAsync(TvMazeUrl + "shows/" + show.Value.ToString(CultureInfo.InvariantCulture) + "/episodes").ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                return (null, false);
            }

            var episodes = new JsonArray();
            foreach (JsonObject e in (JsonNode.Parse(await res.Content.ReadAsStringAsync().ConfigureAwait(false)) as JsonArray ?? []).OfType<JsonObject>())
            {
                string? at = Text(e["airstamp"]) ?? Text(e["airdate"]);
                if (Int(e["season"]) is not int s || Int(e["number"]) is not int number || string.IsNullOrEmpty(at))
                {
                    continue;
                }

                string? title = Text(e["name"]);
                episodes.Add(new JsonObject
                {
                    ["season"] = s,
                    ["number"] = number,
                    ["at"] = at,
                    ["title"] = title is null || Regex.IsMatch(title, "^Episode\\s*\\d+$", RegexOptions.IgnoreCase) ? null : title,
                    ["overview"] = PlainText(Text(e["summary"])),
                    ["thumb"] = Text(e["image"]?["original"]) ?? Text(e["image"]?["medium"]),
                });
            }

            return (episodes, true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Warn("couldn't reach TVmaze for episode details", ex.Message);
            return (null, false);
        }
    }

    /// <summary>AniList's synopsis as plain text: line breaks kept, other tags and spoilers (~!…!~) dropped.</summary>
    private static string? PlainText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = Regex.Replace(text, "~!.*?!~", string.Empty, RegexOptions.Singleline);
        text = Regex.Replace(text, "<br\\s*/?>", "\n", RegexOptions.IgnoreCase);
        text = WebUtility.HtmlDecode(Regex.Replace(text, "<[^>]+>", string.Empty));
        text = Regex.Replace(text, "\n{3,}", "\n\n").Trim();
        return text.Length == 0 ? null : text;
    }

    private Task<IReadOnlyList<(int Media, int Episode, long At)>> AiredScheduleAsync(IEnumerable<int> ids)
    {
        int[] wanted = ids.Distinct().Order().ToArray();
        string key = string.Join(',', wanted);
        if (_aired.TryGetValue(key, out var hit) && hit.Fresh(AiredFor, AiredFailedFor))
        {
            return hit.Value(CancellationToken.None);
        }

        var lookup = new Lookup<IReadOnlyList<(int Media, int Episode, long At)>>(DateTime.UtcNow, FetchAiredAsync(wanted));
        _aired[key] = lookup;
        if (_aired.Count > 2000)
        {
            foreach (var kv in _aired.Where(kv => !kv.Value.Fresh(AiredFor, AiredFailedFor)).ToList())
            {
                _aired.TryRemove(kv.Key, out _);
            }
        }

        return lookup.Value(CancellationToken.None);
    }

    private async Task<(IReadOnlyList<(int Media, int Episode, long At)> Value, bool Ok)> FetchAiredAsync(int[] ids)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        JsonObject? data = await AniListAsync(AiredQuery, new JsonObject { ["ids"] = new JsonArray(ids.Select(i => (JsonNode)i).ToArray()), ["now"] = now }).ConfigureAwait(false);
        if (data == null)
        {
            return ([], false);
        }

        var list = new List<(int, int, long)>();
        foreach (JsonObject s in (data["Page"]?["airingSchedules"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (Int(s["mediaId"]) is int m && Int(s["episode"]) is int ep && Long(s["airingAt"]) is long at)
            {
                list.Add((m, ep, at));
            }
        }

        return (list, true);
    }

    /// <summary>"Season 2", "Final Season Part 2": what a title adds to the first season's, else the whole title.</summary>
    private static string SeasonLabel(string title, string first, int index)
    {
        string numbered = "Season " + (index + 1).ToString(CultureInfo.InvariantCulture);
        if (first.Length > 0 && title.StartsWith(first, StringComparison.OrdinalIgnoreCase)
            && (title.Length == first.Length || !char.IsLetterOrDigit(title[first.Length])))
        {
            string rest = title[first.Length..].TrimStart(' ', ':', '-', '–', '—', '~', ',', '.').TrimEnd();
            return rest.Length > 0 ? rest : numbered;
        }

        return title.Length > 0 ? title : numbered;
    }

    // ---------------------------------------------------------------- franchises (AniList relations)

    private Task<IReadOnlyList<Entry>> FranchiseAsync(int id)
    {
        if (_franchises.TryGetValue(id, out var hit) && hit.Fresh(FranchiseFor, FranchiseFailedFor))
        {
            return hit.Value(CancellationToken.None);
        }

        var lookup = new Lookup<IReadOnlyList<Entry>>(DateTime.UtcNow, KeepOnFailure(WalkAsync(id), hit));
        _franchises[id] = lookup;
        if (_franchises.Count > 5000)
        {
            foreach (var kv in _franchises.Where(kv => !kv.Value.Fresh(FranchiseFor, FranchiseFailedFor)).ToList())
            {
                _franchises.TryRemove(kv.Key, out _);
            }
        }

        return ShareAsync(lookup);
    }

    /// <summary>Once a franchise is known, it is known for each of its entries.</summary>
    private async Task<IReadOnlyList<Entry>> ShareAsync(Lookup<IReadOnlyList<Entry>> lookup)
    {
        IReadOnlyList<Entry> entries = await lookup.Value(CancellationToken.None).ConfigureAwait(false);
        if (lookup.Ok)
        {
            foreach (Entry e in entries)
            {
                _franchises[e.Id] = lookup;
            }
        }

        return entries;
    }

    private async Task<(IReadOnlyList<Entry> Value, bool Ok)> WalkAsync(int start)
    {
        var found = new Dictionary<int, Entry>();
        var asked = new HashSet<int>();
        var next = new List<int> { start };
        for (int ask = 0; ask < FranchiseMaxAsks && next.Count > 0 && found.Count < FranchiseMaxEntries; ask++)
        {
            next = next.Take(50).ToList();
            asked.UnionWith(next);
            JsonObject? data = await AniListAsync(RelationsQuery, new JsonObject { ["ids"] = new JsonArray(next.Select(i => (JsonNode)i).ToArray()) }).ConfigureAwait(false);
            if (data?["Page"]?["media"] is not JsonArray { Count: > 0 } media)
            {
                return (found.Values.ToList(), false);
            }

            var reached = new List<int>();
            foreach (JsonObject m in media.OfType<JsonObject>())
            {
                Visit(m, found, reached);
            }

            next = reached.Where(i => !found.ContainsKey(i) && !asked.Contains(i)).Distinct().ToList();
        }

        return (found.Values.ToList(), true);
    }

    /// <summary>Keeps an entry and follows its prequel and sequel links: into the entries the answer has whole, else for the next ask.</summary>
    private static void Visit(JsonObject m, Dictionary<int, Entry> found, List<int> reached)
    {
        if (Entry.Parse(m) is not { } e || !found.TryAdd(e.Id, e))
        {
            return;
        }

        foreach (JsonObject edge in (m["relations"]?["edges"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (Text(edge["relationType"]) is not ("PREQUEL" or "SEQUEL") || edge["node"] is not JsonObject node || Text(node["type"]) != "ANIME")
            {
                continue;
            }

            if (node.ContainsKey("relations"))
            {
                Visit(node, found, reached);
            }
            else if (Int(node["id"]) is int id)
            {
                reached.Add(id);
            }
        }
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
            var linkOf = own.ToDictionary(kv => kv.Key, kv => kv.Value.Result.FirstOrDefault(l => l.AniList == kv.Key));
            var shows = linkOf.Values.Select(l => l?.Imdb).Where(v => v != null).Distinct().ToDictionary(v => v!, v => LinksAsync("imdb:" + v));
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
                    ["mal"] = m.Mal ?? linkOf[m.Id]?.Mal,
                    ["kitsu"] = linkOf[m.Id]?.Kitsu,
                };

                // On an IMDb show the episode is numbered across the parts of its season.
                if (linkOf[m.Id]?.Imdb is { } imdb)
                {
                    Season? season = Seasons(shows[imdb].Result, media).FirstOrDefault(s => s.Offsets.ContainsKey(m.Id));
                    if (season?.Number is int n)
                    {
                        item["imdb"] = imdb;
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

    // A temporary outage must not replace a working season list or ID mapping
    // with an empty response. Keep the failure TTL so we still refresh it.
    private static async Task<(IReadOnlyList<T> Value, bool Ok)> KeepOnFailure<T>(
        Task<(IReadOnlyList<T> Value, bool Ok)> refresh, Lookup<IReadOnlyList<T>>? previous)
    {
        var result = await refresh.ConfigureAwait(false);
        if (result.Ok || previous == null) return result;
        var earlier = await previous.Value(CancellationToken.None).ConfigureAwait(false);
        return earlier.Count > result.Value.Count ? (earlier, false) : result;
    }

    private Task<IReadOnlyList<Link>> LinksAsync(string key, bool forSeasons = false)
    {
        if (_links.TryGetValue(key, out var hit) && hit.Fresh(LinksFor, forSeasons ? FranchiseFailedFor : LinksFailedFor))
        {
            return hit.Value(CancellationToken.None);
        }

        var lookup = new Lookup<IReadOnlyList<Link>>(DateTime.UtcNow, KeepOnFailure(FetchLinksAsync(key), hit));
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
        var (links, ok) = await FetchArmAsync(key).ConfigureAwait(false);

        // arm.haglund.dev takes a while to list new shows; AniList knows their MyAnimeList IDs from the start.
        if (links.Count == 0 && key.StartsWith("mal:", StringComparison.Ordinal) && int.TryParse(key[4..], NumberStyles.None, CultureInfo.InvariantCulture, out int mal))
        {
            JsonObject? data = await AniListAsync(ByMalQuery, new JsonObject { ["ids"] = new JsonArray(mal) }).ConfigureAwait(false);
            if (data == null)
            {
                return (links, false);
            }

            return ((data["Page"]?["media"] as JsonArray ?? []).OfType<JsonObject>().Select(Remember).Select(m => new Link(m.Id, null, null, null, m.Mal)).Take(1).ToList(), true);
        }

        return (links, ok);
    }

    private async Task<(IReadOnlyList<Link> Value, bool Ok)> FetchArmAsync(string key)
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
                    links.Add(new Link(anilist, Text(o["imdb"]), Int(o["thetvdb-season"]), Int(o["kitsu"]), Int(o["myanimelist"]), Int(o["thetvdb"])));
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
        public bool Ok => task.IsCompletedSuccessfully && task.Result.Ok;

        public bool Fresh(TimeSpan good, TimeSpan bad)
            => !task.IsCompleted || DateTime.UtcNow - at < (Ok ? good : bad);

        public async Task<T> Value(CancellationToken ct) => (await task.WaitAsync(ct).ConfigureAwait(false)).Value;
    }

    /// <summary>One AniList entry of a show: its IMDb ID and TVDB season, Kitsu and MyAnimeList IDs when known.</summary>
    /// <summary>A title's IDs elsewhere. Season is its TVDB season (IMDb shows are numbered so too), Tvdb the show's.</summary>
    private sealed record Link(int AniList, string? Imdb, int? Season, int? Kitsu, int? Mal, int? Tvdb = null);

    /// <summary>An AniList entry as the franchise walk sees it.</summary>
    private sealed record Entry(int Id, int? Mal, string? Format, string? Status, int? Episodes, string? English, string? Romaji, int Start, int? Year)
    {
        public static Entry? Parse(JsonObject m)
        {
            if (Int(m["id"]) is not int id || Text(m["type"]) != "ANIME")
            {
                return null;
            }

            JsonNode? d = m["startDate"];
            int? year = Int(d?["year"]);
            int start = ((year ?? 9999) * 10000) + ((Int(d?["month"]) ?? 99) * 100) + (Int(d?["day"]) ?? 99);
            return new Entry(id, Int(m["idMal"]), Text(m["format"]), Text(m["status"]), Int(m["episodes"]), Text(m["title"]?["english"]), Text(m["title"]?["romaji"]), start, year);
        }
    }

    private sealed class Media
    {
        public int Id { get; init; }

        public int? Mal { get; init; }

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
                Mal = Int(m["idMal"]),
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

        public int? Episodes { get; init; }

        public string? Status { get; init; }

        /// <summary>When the first part starts, as yyyymmdd (unknown parts as 99).</summary>
        public int Start { get; init; }

        private int? Score { get; init; }

        private int? Duration { get; init; }

        private string? Format { get; init; }

        public (int Episode, long At)? Next { get; init; }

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
                Start = parts.Min(p => p.Media.Start),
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
