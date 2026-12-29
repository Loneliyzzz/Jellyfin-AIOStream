using System.Globalization;
using System.Net;
using System.Net.Mime;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
// Optional in-process contract. Only framework types cross Jellyfin's plugin load contexts.
using AioPlayback = System.Action<(System.Guid User, string? Device, System.Guid Session,
    System.Guid Item, System.Guid? Series, int? Season, int? Episode, long Position, long Runtime, bool Stopped)>;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// The Stream page and its API.
///
/// The page and the button script are anonymous (a plain page load carries no Jellyfin token); the
/// page then calls the API with the signed-in user's token. The playback endpoints take a ticket
/// instead of a token, because a video element can't send headers: tickets are random, short-lived
/// and only handed out to signed-in users by <see cref="GetStreams"/>.
/// </summary>
[ApiController]
[Route("AioStream")]
[Authorize]
public class StreamController : ControllerBase
{
    private readonly AioClient _aio;
    private readonly TicketStore _tickets;
    private readonly MediaTools _media;
    private readonly SourceCache _cache;
    private readonly IServerSettings _server;
    private readonly MkvSubtitles _mkv;
    private readonly AnimeSchedule _anime;
    private readonly UserDataStore _userData;
    private readonly AniListAccounts _aniList;
    private readonly IAuthorizationContext _auth;
    private readonly NowPlayingArt _art;
    private readonly IServerApplicationHost _host;
    private readonly ILogger<StreamController> _log;

    public StreamController(AioClient aio, TicketStore tickets, MediaTools media, SourceCache cache, IServerSettings server, MkvSubtitles mkv, AnimeSchedule anime, UserDataStore userData, AniListAccounts aniList, IAuthorizationContext auth, NowPlayingArt art, IServerApplicationHost host, ILogger<StreamController> log)
    {
        _aniList = aniList;
        _art = art;
        _host = host;
        _anime = anime;
        _userData = userData;
        _auth = auth;
        _mkv = mkv;
        _cache = cache;
        _server = server;
        _aio = aio;
        _tickets = tickets;
        _media = media;
        _log = log;
    }

    // ---------------------------------------------------------------- page + button

    /// <summary>Old address of the page. Paths ending in "/web" are treated as Jellyfin's own page by
    /// several plugins (Jellyfin Enhanced, JavaScript Injector, File Transformation…), which inject into it.</summary>
    [HttpGet("Web")]
    [AllowAnonymous]
    public ActionResult OldPage() => Redirect("Watch" + Request.QueryString);

    [HttpGet("Watch")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Text.Html)]
    public ActionResult GetPage()
    {
        string? html = Resource("streamPage.html");
        if (html == null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-cache";
        return Content(html, MediaTypeNames.Text.Html);
    }

    /// <summary>The page's tab icon, and its home-screen icon on iOS.</summary>
    [HttpGet("Icon.png")]
    [AllowAnonymous]
    public ActionResult GetIcon()
    {
        Stream? stream = typeof(StreamController).Assembly.GetManifestResourceStream("icon.png");
        if (stream == null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=86400";
        return File(stream, "image/png");
    }

    /// <summary>The header button. Loaded by File Transformation's index.html patch or JavaScript Injector.</summary>
    [HttpGet("Button.js")]
    [AllowAnonymous]
    [Produces("application/javascript")]
    public ActionResult GetButtonScript()
    {
        string? js = Resource("button.js");
        if (js == null)
        {
            return NotFound();
        }

        PluginConfiguration c = Plugin.Settings;
        string settings = JsonSerializer.Serialize(new
        {
            configured = AioClient.BaseUrl(c.ManifestUrl) != null,
            adminOnly = c.AdminOnly,
            everywhere = c.ButtonEverywhere,
        });
        Response.Headers.CacheControl = "no-cache";
        return Content("window.__aioStreamSettings=" + settings + ";\n" + js, "application/javascript");
    }

    // ---------------------------------------------------------------- browsing

    /// <summary>What depends on where the viewer is: asked again as playback starts, since a phone moves between networks.</summary>
    [HttpGet("Where")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult GetWhere()
    {
        if (Forbidden())
        {
            return Forbid();
        }

        var result = new JsonObject();
        AddViewer(result);
        return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>Whether player <paramref name="p"/> would have to wait for a conversion: a video element can't tell why it was refused one.</summary>
    [HttpGet("Busy")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult GetBusy([FromQuery] string? p) =>
        Forbidden() ? Forbid() : Content(new JsonObject { ["busy"] = _media.IsBusy(PlayerId(p)) }.ToJsonString(), MediaTypeNames.Application.Json);

    /// <summary>
    /// Random bytes for the page to time, for its Auto quality: what the viewer's connection takes can only be seen from
    /// their device, since a proxy or tunnel on the way takes data faster. The page stops after about two seconds.
    /// </summary>
    [HttpGet("Speed")]
    public async Task<ActionResult> GetSpeed(CancellationToken ct)
    {
        const int Pieces = 192, PieceSize = 65536; // 12 MB
        if (Forbidden())
        {
            return Forbid();
        }

        MediaTools.NoBuffering(Response, MediaTypeNames.Application.Octet);
        Response.ContentLength = Pieces * PieceSize;
        byte[] piece = new byte[PieceSize];
        try
        {
            for (int i = 0; i < Pieces; i++)
            {
                Random.Shared.NextBytes(piece); // noise: nothing on the way can make it smaller
                await Response.Body.WriteAsync(piece, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // It has seen enough.
        }

        return new EmptyResult();
    }

    private void AddViewer(JsonObject result)
    {
        ViewerNetwork network = _server.NetworkOf(HttpContext, _host.SystemId);
        result["remote"] = !_server.IsLocal(HttpContext);
        result["maxBitrate"] = BitrateLimit();
        result["place"] = network.Place;
        result["network"] = network.Id;
    }

    /// <summary>What the page needs to start: the addon's catalogs and the playback options.</summary>
    [HttpGet("Config")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> GetConfig(CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        PluginConfiguration c = Plugin.Settings;
        var result = new JsonObject
        {
            ["configured"] = AioClient.BaseUrl(c.ManifestUrl) != null,
            ["proxy"] = c.ProxyStreams,
            ["remux"] = c.AllowRemux && _media.HasFfmpeg,
            ["transcode"] = c.AllowRemux && c.AllowVideoTranscode && _media.HasFfmpeg,
            ["probe"] = _media.HasFfprobe,
            ["embeddedSubs"] = _media.HasFfmpeg,
            ["homeRows"] = Math.Clamp(c.HomeRows, 1, 50),
            ["isAdmin"] = User.IsInRole("Administrator"),
            ["version"] = typeof(StreamController).Assembly.GetName().Version?.ToString(),
            ["maxHeight"] = Math.Clamp(c.MaxTranscodeHeight, 360, 2160),
            ["hardware"] = c.UseHardwareEncoding ? _server.Hardware?.Type : null,
            ["toneMap"] = _server.HasFilter("tonemapx"),
            ["calendar"] = CalendarPath(),
            ["subIndex"] = true,
            ["jassub"] = JassubVersion,
        };
        AddViewer(result);
        if (result["configured"]!.GetValue<bool>() == false)
        {
            return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
        }

        try
        {
            JsonObject? manifest = await _aio.GetManifestAsync(ct).ConfigureAwait(false);
            result["addon"] = new JsonObject
            {
                ["name"] = manifest?["name"]?.DeepClone(),
                ["version"] = manifest?["version"]?.DeepClone(),
                ["logo"] = manifest?["logo"]?.DeepClone(),
            };
            result["catalogs"] = Catalogs(manifest);
            result["resources"] = Resources(manifest);
            result["types"] = manifest?["types"]?.DeepClone() ?? new JsonArray();
        }
        catch (AddonUnavailableException ex)
        {
            result["error"] = ex.Message;
        }

        return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
    }

    [HttpGet("Catalog")]
    [Produces(MediaTypeNames.Application.Json)]
    public Task<ActionResult> GetCatalog(
        [FromQuery] string type,
        [FromQuery] string id,
        [FromQuery] string? search,
        [FromQuery] string? genre,
        [FromQuery] int skip,
        CancellationToken ct)
        => Addon(async () =>
        {
            JsonObject? catalog = await _aio.GetCatalogAsync(type, id, AioClient.Extra(search, skip, genre), ct).ConfigureAwait(false);
            return catalog ?? new JsonObject { ["metas"] = new JsonArray() };
        });

    [HttpGet("Meta")]
    [Produces(MediaTypeNames.Application.Json)]
    public Task<ActionResult> GetMeta([FromQuery] string type, [FromQuery] string id, CancellationToken ct)
        => Addon(async () =>
        {
            JsonObject? meta = await _aio.GetMetaAsync(type, id, ct).ConfigureAwait(false);
            return meta ?? new JsonObject();
        });

    // ---------------------------------------------------------------- streams

    /// <summary>
    /// The addon's streams for a movie or episode, reduced to what the source list shows. Each playable
    /// stream gets a ticket; the link itself stays here unless direct play is configured.
    /// </summary>
    [HttpGet("Streams")]
    [Produces(MediaTypeNames.Application.Json)]
    public Task<ActionResult> GetStreams([FromQuery] string type, [FromQuery] string id, CancellationToken ct)
        => Addon(async () =>
        {
            JsonObject? reply = await _aio.GetStreamsAsync(type, id, ct).ConfigureAwait(false);
            var streams = new JsonArray();
            var subtitles = new JsonArray();
            string? firstError = null;
            bool direct = !Plugin.Settings.ProxyStreams;

            foreach (JsonObject s in (reply?["streams"] as JsonArray ?? []).OfType<JsonObject>())
            {
                JsonObject? data = s["streamData"] as JsonObject;
                JsonObject? hints = s["behaviorHints"] as JsonObject;
                string? url = Str(s["url"]);
                string? error = Str(data?["error"]?["title"]);
                if (error != null || !TicketStore.IsHttp(url))
                {
                    firstError ??= error ?? (s["infoHash"] != null ? "Only torrent results came back: AIOStreams needs a debrid service to give playable links." : null);
                    continue;
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (hints?["proxyHeaders"]?["request"] is JsonObject req)
                {
                    foreach (var kv in req)
                    {
                        if (Str(kv.Value) is { } v)
                        {
                            headers[kv.Key] = v;
                        }
                    }
                }

                string? filename = Str(data?["filename"]) ?? Str(hints?["filename"]);
                StreamTicket ticket = _tickets.Create(url!, headers, filename);
                JsonObject? parsed = data?["parsedFile"] as JsonObject;
                var item = new JsonObject
                {
                    ["ticket"] = ticket.Id,
                    ["name"] = Str(s["name"]) ?? string.Empty,
                    ["description"] = Str(s["description"]) ?? Str(s["title"]) ?? string.Empty,
                    ["filename"] = filename,
                    ["size"] = Num(data?["size"]) ?? Num(hints?["videoSize"]),
                    ["resolution"] = Str(parsed?["resolution"]),
                    ["quality"] = Str(parsed?["quality"]),
                    ["encode"] = Str(parsed?["encode"]),
                    ["visualTags"] = parsed?["visualTags"]?.DeepClone(),
                    ["audioTags"] = parsed?["audioTags"]?.DeepClone(),
                    ["languages"] = parsed?["languages"]?.DeepClone(),
                    ["releaseGroup"] = Str(parsed?["releaseGroup"]),
                    ["service"] = Str(data?["service"]?["id"]),
                    ["cached"] = data?["service"]?["cached"]?.DeepClone(),
                    ["kind"] = Str(data?["type"]),
                    ["indexer"] = Str(data?["indexer"]),
                    ["seeders"] = Num(data?["torrent"]?["seeders"]),
                    ["duration"] = Num(data?["duration"]),
                    ["notWebReady"] = hints?["notWebReady"]?.GetValueKind() == JsonValueKind.True,
                };
                if (direct && headers.Count == 0)
                {
                    item["url"] = url;
                }

                streams.Add(item);

                foreach (JsonObject sub in (s["subtitles"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    AddSubtitle(subtitles, sub);
                }
            }

            var result = new JsonObject { ["streams"] = streams, ["subtitles"] = subtitles };
            if (streams.Count == 0 && firstError != null)
            {
                result["error"] = firstError;
            }

            return result;
        });

    /// <summary>Subtitles from the addon's subtitles resource (e.g. OpenSubtitles wrapped by AIOStreams).</summary>
    [HttpGet("Subtitles")]
    [Produces(MediaTypeNames.Application.Json)]
    public Task<ActionResult> GetSubtitles([FromQuery] string type, [FromQuery] string id, CancellationToken ct)
        => Addon(async () =>
        {
            var list = new JsonArray();
            JsonObject? reply = await _aio.GetSubtitlesAsync(type, id, ct).ConfigureAwait(false);
            foreach (JsonObject sub in (reply?["subtitles"] as JsonArray ?? []).OfType<JsonObject>())
            {
                AddSubtitle(list, sub);
            }

            return new JsonObject { ["subtitles"] = list };
        });

    // ---------------------------------------------------------------- anime airing (AniList)

    /// <summary>Anime episodes that aired in the last week (the home's "Latest Episodes"), newest first.</summary>
    [HttpGet("Latest")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> GetLatest(CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        JsonObject result = await _anime.LatestAsync(ct).ConfigureAwait(false);
        return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>Next episode and episode counts of anime titles, by the page's title IDs (comma separated).</summary>
    [HttpGet("Airing")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> GetAiring([FromQuery] string? ids, CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        JsonObject result = await _anime.NextAsync((ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), ct).ConfigureAwait(false);
        return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>
    /// The other seasons of an anime whose metadata has one title per season (MyAnimeList, Kitsu or AniList
    /// IDs), as IDs of the same kind.
    /// </summary>
    [HttpGet("Related")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> GetRelated([FromQuery] string? id, [FromQuery(Name = "as")] string? asKind, [FromQuery] int? season, CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        JsonObject result = await _anime.RelatedAsync(id ?? string.Empty, asKind, season, ct).ConfigureAwait(false);
        return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>The episodes of an anime title that have aired (AniList's schedule), for those the metadata doesn't list yet.</summary>
    [HttpGet("Aired")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> GetAired([FromQuery] string? id, CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        JsonObject result = await _anime.AiredAsync(id ?? string.Empty, ct).ConfigureAwait(false);
        return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>An anime episode's opening and ending from AniSkip, for skip intro / ending when the file has no such chapters.</summary>
    [HttpGet("SkipTimes")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> GetSkipTimes([FromQuery] string? id, [FromQuery] double length, CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        JsonObject result = await _anime.SkipTimesAsync(id ?? string.Empty, length, ct).ConfigureAwait(false);
        return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>About the anime an episode belongs to (AniList), for the watch page under the episode.</summary>
    /// <summary>The IDs the page reports playback with, so Jellyfin's session shows the title's poster (see <see cref="NowPlayingArt"/>).</summary>
    [HttpGet("NowPlaying")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> GetNowPlaying([FromServices] IMemoryCache cache, [FromQuery] string? type, [FromQuery] string? id, [FromQuery] string? video)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(id) || type.Length > 40 || id.Length > 300 || video?.Length > 300)
        {
            return BadRequest();
        }

        (Guid item, Guid series) = _art.Register(type, id, video);
        var ids = new JsonObject { ["item"] = item.ToString(), ["series"] = series.ToString(), ["serverId"] = _host.SystemId };
        if (PlaybackSink() != null && await SignedInUserAsync().ConfigureAwait(false) is Guid user)
        {
            var session = Guid.NewGuid();
            cache.Set(("AioStream", session), new Viewing(user, item, string.IsNullOrEmpty(video) ? null : series),
                new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromHours(12), Size = 1 });
            ids["tracking"] = session.ToString();
        }

        return Content(ids.ToJsonString(), MediaTypeNames.Application.Json);
    }

    private sealed record Viewing(Guid User, Guid Item, Guid? Series);

    private AioPlayback? PlaybackSink() =>
        HttpContext.RequestServices.GetKeyedService<AioPlayback>("AioStream.Playback.v1");

    public sealed record PlaybackReport(Guid Session, string Ticket,
        int? Season, int? Episode, long Position, long Runtime, bool Stopped);

    [HttpPost("Playback")]
    public async Task<ActionResult> ReportPlayback([FromServices] IMemoryCache cache, [FromBody] PlaybackReport report)
    {
        var auth = await _auth.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
        if (Forbidden() || !auth.IsAuthenticated || auth.IsApiKey || auth.UserId == Guid.Empty)
        {
            return Forbid();
        }

        var key = ("AioStream", report.Session);
        if (report.Position < 0 || report.Runtime < 0 ||
            !cache.TryGetValue<Viewing>(key, out var viewing) || viewing?.User != auth.UserId ||
            _tickets.Get(report.Ticket) is not { IsSubtitle: false } ticket)
        {
            return BadRequest();
        }

        // Prefer the actual file duration, including for remuxes and resumed streams.
        long runtime = report.Runtime;
        if (report.Stopped)
        {
            cache.Remove(key);
            if (MediaTools.DurationOf(ticket) is double seconds && seconds < TimeSpan.MaxValue.TotalSeconds)
            {
                runtime = TimeSpan.FromSeconds(seconds).Ticks;
            }
        }

        PlaybackSink()?.Invoke((auth.UserId, auth.DeviceId, report.Session, viewing.Item,
            viewing.Series, report.Season, report.Episode, report.Position, runtime, report.Stopped));
        return NoContent();
    }

    [HttpGet("Details")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> GetDetails([FromQuery] string? id, CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        JsonObject result = await _anime.DetailsAsync(id ?? string.Empty, ct).ConfigureAwait(false);
        return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>A title's episodes from TVmaze, for those its metadata has no details of yet.</summary>
    [HttpGet("EpisodeGuide")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> GetEpisodeGuide([FromQuery] string? id, [FromQuery] int? season, CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        JsonObject result = await _anime.EpisodeGuideAsync(id ?? string.Empty, season, ct).ConfigureAwait(false);
        return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>Other people's comments on an episode, from its discussion thread on AniList's forum.</summary>
    [HttpGet("Comments")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> GetComments([FromQuery] string? id, CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        JsonObject result = await _anime.CommentsAsync(id ?? string.Empty, ct).ConfigureAwait(false);
        return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>An AniList entry's IDs elsewhere (MyAnimeList, Kitsu, IMDb and its season), for the home's calendar.</summary>
    [HttpGet("Find")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> GetFind([FromQuery] int anilist, CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        if (anilist <= 0)
        {
            return BadRequest();
        }

        JsonObject result = await _anime.FindAsync(anilist, ct).ConfigureAwait(false);
        return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
    }

    // ---------------------------------------------------------------- the signed-in user's data

    /// <summary>Everything the page keeps for the signed-in user: { docs: { watch: …, subs: … } }.</summary>
    [HttpGet("UserData")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> GetUserData(CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        if (await SignedInUserAsync().ConfigureAwait(false) is not Guid user)
        {
            return Problem("This needs a signed-in user.", statusCode: StatusCodes.Status400BadRequest);
        }

        JsonObject docs = await _userData.ReadAsync(user, ct).ConfigureAwait(false);
        return Content(new JsonObject { ["docs"] = docs }.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>Changes one of the signed-in user's documents (see <see cref="UserDataStore.ChangeAsync"/>).</summary>
    [HttpPost("UserData/{doc}")]
    [RequestSizeLimit(UserDataStore.MaxUserBytes)]
    public async Task<ActionResult> ChangeUserData([FromRoute] string doc, CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        if (await SignedInUserAsync().ConfigureAwait(false) is not Guid user)
        {
            return Problem("This needs a signed-in user.", statusCode: StatusCodes.Status400BadRequest);
        }

        JsonObject? change;
        try
        {
            change = await JsonNode.ParseAsync(Request.Body, cancellationToken: ct).ConfigureAwait(false) as JsonObject;
        }
        catch (JsonException)
        {
            change = null;
        }

        if (change == null)
        {
            return Problem("Expected a JSON object.", statusCode: StatusCodes.Status400BadRequest);
        }

        string? error = await _userData.ChangeAsync(user, doc, change, ct).ConfigureAwait(false);
        return error == null ? NoContent() : Problem(error, statusCode: StatusCodes.Status400BadRequest);
    }

    // ---------------------------------------------------------------- AniList (the signed-in user's list)

    /// <summary>Whether AniList can be connected here, and the signed-in user's account: { available, connected, name, avatar, expired }.</summary>
    [HttpGet("AniList")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> GetAniList(CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        if (await SignedInUserAsync().ConfigureAwait(false) is not Guid user)
        {
            return Problem("This needs a signed-in user.", statusCode: StatusCodes.Status400BadRequest);
        }

        JsonObject status = await _aniList.StatusAsync(user, ct).ConfigureAwait(false);
        return Content(status.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>AniList's sign-in page for the signed-in user: { url }. redirect is the callback's full address as the browser reaches it.</summary>
    [HttpPost("AniList/Connect")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> ConnectAniList([FromQuery] string? redirect)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        if (await SignedInUserAsync().ConfigureAwait(false) is not Guid user)
        {
            return Problem("This needs a signed-in user.", statusCode: StatusCodes.Status400BadRequest);
        }

        if (!AniListAccounts.Available)
        {
            return Problem("AniList isn't set up on this server.", statusCode: StatusCodes.Status404NotFound);
        }

        string? url = _aniList.StartUrl(user, redirect);
        return url == null
            ? Problem("That isn't this server's AniList return address.", statusCode: StatusCodes.Status400BadRequest)
            : Content(new JsonObject { ["url"] = url }.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>Where AniList sends the browser back after signing in (anonymous: a plain navigation carries no token; the state says who).</summary>
    [HttpGet("AniList/Callback")]
    [AllowAnonymous]
    public async Task<ActionResult> AniListCallback([FromQuery] string? code, [FromQuery] string? state, CancellationToken ct)
    {
        bool ok = await _aniList.FinishAsync(state, code, ct).ConfigureAwait(false);
        return Redirect("../Watch?anilist=" + (ok ? "connected" : "failed"));
    }

    [HttpPost("AniList/Disconnect")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> DisconnectAniList(CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        if (await SignedInUserAsync().ConfigureAwait(false) is not Guid user)
        {
            return Problem("This needs a signed-in user.", statusCode: StatusCodes.Status400BadRequest);
        }

        await _aniList.RemoveAsync(user, ct).ConfigureAwait(false);
        JsonObject status = await _aniList.StatusAsync(user, ct).ConfigureAwait(false);
        return Content(status.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>
    /// An episode (or movie) the signed-in user finished: updates their AniList list (see <see cref="AniListAccounts.TrackAsync"/>);
    /// { result: "skipped" } for a title AniList doesn't have.
    /// </summary>
    [HttpPost("AniList/Track")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> TrackAniList([FromQuery] string? id, CancellationToken ct)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        if (await SignedInUserAsync().ConfigureAwait(false) is not Guid user)
        {
            return Problem("This needs a signed-in user.", statusCode: StatusCodes.Status400BadRequest);
        }

        if (string.IsNullOrWhiteSpace(id) || id.Length > 200)
        {
            return Problem("Which episode?", statusCode: StatusCodes.Status400BadRequest);
        }

        (int AniList, int? Mal, int Episode)? entry;
        try
        {
            entry = await _anime.EpisodeEntryAsync(id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return Content(new JsonObject { ["result"] = "error", ["message"] = "Couldn't look the title up on AniList." }.ToJsonString(), MediaTypeNames.Application.Json);
        }

        JsonObject result = entry is { AniList: > 0 } e
            ? await _aniList.TrackAsync(user, e.AniList, e.Episode, ct).ConfigureAwait(false)
            : new JsonObject { ["result"] = "skipped" };
        return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
    }

    /// <summary>The Jellyfin user the request was made as (null for an API key).</summary>
    private async Task<Guid?> SignedInUserAsync()
    {
        AuthorizationInfo info = await _auth.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
        return info.IsAuthenticated && !info.IsApiKey && info.UserId != Guid.Empty ? info.UserId : null;
    }

    // ---------------------------------------------------------------- playback (ticket-gated)

    /// <summary>Tracks and duration, so the page can decide between direct play, repackaging and converting.</summary>
    [HttpGet("Probe/{ticket}")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> Probe([FromRoute] string ticket, [FromQuery] int sub, [FromQuery(Name = "t")] double? start, [FromQuery] string? lang, CancellationToken ct)
    {
        StreamTicket? t = _tickets.Get(ticket);
        if (t == null || t.IsSubtitle)
        {
            return NotFound();
        }

        // sub=1: the page will likely show embedded subtitles, sub=2: drawn with libass (fonts too). Reading
        // the file's subtitle index takes a few round trips to the source: do it alongside the probe, with the
        // lines where playback starts (t, in seconds) in the language the page will likely pick (lang).
        if (sub > 0)
        {
            long? startMs = start is double s && double.IsFinite(s) ? (long)(Math.Max(0, s) * 1000) : null;
            string? language = lang is { Length: >= 2 and <= 8 } && lang.All(char.IsAsciiLetter) ? lang : null;
            _mkv.Warm(t, sub > 1, startMs, language);
        }

        try
        {
            string? probe = await _media.ProbeAsync(t, ct).ConfigureAwait(false);
            return Content(probe ?? "{}", MediaTypeNames.Application.Json);
        }
        catch (HttpRequestException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    [HttpGet("Keyframe/{ticket}")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> Keyframe([FromRoute] string ticket, [FromQuery] double t, CancellationToken ct)
    {
        StreamTicket? st = _tickets.Get(ticket);
        if (st == null || st.IsSubtitle)
        {
            return NotFound();
        }

        double k = await _media.KeyframeAsync(st, double.IsFinite(t) ? Math.Max(0, t) : 0, ct).ConfigureAwait(false);
        return Content("{\"t\":" + k.ToString("0.###", CultureInfo.InvariantCulture) + "}", MediaTypeNames.Application.Json);
    }

    /// <summary>The file as is, relayed with range support (seekable; also what "Open in VLC" uses).</summary>
    [HttpGet("Play/{ticket}")]
    [HttpHead("Play/{ticket}")]
    [HttpGet("Play/{ticket}/{name}")]
    [HttpHead("Play/{ticket}/{name}")]
    [AllowAnonymous]
    public async Task Play([FromRoute] string ticket, CancellationToken ct)
    {
        StreamTicket? t = _tickets.Get(ticket);
        if (t == null || t.IsSubtitle || !Plugin.Settings.ProxyStreams)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        MediaTools.Unbuffer(Response);
        long start = 0;
        long? end = null;
        bool ranged = false;
        if (System.Net.Http.Headers.RangeHeaderValue.TryParse(Request.Headers.Range.ToString(), out var range)
            && string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
            && range.Ranges.Count == 1
            && range.Ranges.First().From is long from)
        {
            ranged = true;
            start = from;
            end = range.Ranges.First().To;
        }

        try
        {
            int status = await _cache.SendAsync(
                t,
                start,
                end,
                HttpMethods.IsHead(Request.Method),
                (size, first, last, type) =>
                {
                    Response.StatusCode = ranged ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
                    if (string.IsNullOrEmpty(type) || type == "application/octet-stream" || type == "binary/octet-stream")
                    {
                        type = GuessType(t.Filename ?? string.Empty);
                    }

                    Response.ContentType = type;
                    Response.ContentLength = last - first + 1;
                    if (ranged)
                    {
                        Response.Headers.ContentRange = $"bytes {first.ToString(CultureInfo.InvariantCulture)}-{last.ToString(CultureInfo.InvariantCulture)}/{size.ToString(CultureInfo.InvariantCulture)}";
                    }

                    Response.Headers.AcceptRanges = "bytes";
                    Response.Headers.CacheControl = "no-store";
                    if (!string.IsNullOrEmpty(t.Filename))
                    {
                        Response.Headers.ContentDisposition = "inline; filename*=UTF-8''" + Uri.EscapeDataString(t.Filename);
                    }

                    return Task.CompletedTask;
                },
                Response.Body,
                ct).ConfigureAwait(false);
            if (status != 0 && !Response.HasStarted)
            {
                Response.StatusCode = status;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException)
        {
            // Seeking, pausing for long, or closing the player.
        }
    }

    /// <summary>Repackaged (or converted) for the browser with Jellyfin's ffmpeg, from <paramref name="t"/> seconds.</summary>
    [HttpGet("Remux/{ticket}")]
    [AllowAnonymous]
    public async Task Remux([FromRoute] string ticket, [FromQuery] double t, [FromQuery] int a, [FromQuery] int vt, [FromQuery] string? p, [FromQuery] long? b, [FromQuery] int? q, [FromQuery] long? g, CancellationToken ct)
    {
        PluginConfiguration c = Plugin.Settings;
        StreamTicket? st = _tickets.Get(ticket);
        if (st == null || st.IsSubtitle || !c.AllowRemux || !_media.HasFfmpeg)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (_media.IsOutdated(PlayerId(p), g))
        {
            Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        bool transcode = vt == 1 && c.AllowVideoTranscode;
        t = double.IsFinite(t) ? Math.Max(0, t) : 0;
        try
        {
            if (st.Probe == null)
            {
                await _media.ProbeAsync(st, ct).ConfigureAwait(false);
            }

            await _media.RemuxAsync(st, Response, Math.Max(0, t), a, transcode, PlayerId(p), RemuxBitrate(b), q ?? 0, g, ct).ConfigureAwait(false);
        }
        catch (ConversionsFullException)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
        catch (HttpRequestException ex)
        {
            _log.LogWarning("AIO Stream: remux failed to open the stream: {Message}", ex.Message);
            if (!Response.HasStarted)
            {
                Response.StatusCode = StatusCodes.Status502BadGateway;
            }
        }
    }

    /// <summary>
    /// Like <see cref="Remux"/>, as HLS: Apple's players (Safari, every browser on iOS, the Jellyfin iOS app) can't
    /// play a stream of MP4 that has no byte ranges. Answers <c>{"id":"…"}</c> once the first segment is ready;
    /// the playlist is then at <c>Hls/{id}/index.m3u8</c>. With <paramref name="next"/> the page only wants it ready
    /// for later (see <see cref="MediaTools.StartHlsAsync"/>).
    /// </summary>
    [HttpGet("HlsStart/{ticket}")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> HlsStart([FromRoute] string ticket, [FromQuery] double t, [FromQuery] int a, [FromQuery] int vt, [FromQuery] string? p, [FromQuery] long? b, [FromQuery] int? q, [FromQuery] long? g, [FromQuery] int next, CancellationToken ct)
    {
        PluginConfiguration c = Plugin.Settings;
        StreamTicket? st = _tickets.Get(ticket);
        string? player = PlayerId(p);
        if (st == null || st.IsSubtitle || !c.AllowRemux || !_media.HasFfmpeg || player == null)
        {
            return NotFound();
        }

        // The page has asked for a newer start (a quick seek or source switch): this one must not replace it.
        if (next != 1 && _media.IsOutdated(player, g))
        {
            return StatusCode(StatusCodes.Status409Conflict);
        }

        bool transcode = vt == 1 && c.AllowVideoTranscode;
        t = double.IsFinite(t) ? Math.Max(0, t) : 0;
        try
        {
            if (st.Probe == null)
            {
                await _media.ProbeAsync(st, ct).ConfigureAwait(false);
            }

            string? id = await _media.StartHlsAsync(st, t, a, transcode, player, RemuxBitrate(b), q ?? 0, g, next == 1, ct).ConfigureAwait(false);
            return id == null
                ? Problem("The server's ffmpeg couldn't " + (transcode ? "convert" : "repackage") + " this source.", statusCode: StatusCodes.Status502BadGateway)
                : Content(new JsonObject { ["id"] = id, ["playlist"] = _media.Hls(id)?.MasterPlaylist() != null ? "master.m3u8" : "index.m3u8" }.ToJsonString(), MediaTypeNames.Application.Json);
        }
        catch (ConversionsFullException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (HttpRequestException ex)
        {
            _log.LogWarning("AIO Stream: HLS stream failed to open the source: {Message}", ex.Message);
            return Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
        catch (StaleStartException)
        {
            return StatusCode(StatusCodes.Status409Conflict);
        }
        catch (OperationCanceledException)
        {
            // The page gave up waiting or moved on (the stream was stopped with it).
            return new EmptyResult();
        }
    }

    /// <summary>
    /// An HLS stream's playlist, init segment or a segment. The stream's random id grants access, as a ticket does:
    /// the player's requests carry no token.
    /// </summary>
    [HttpGet("Hls/{id}/{file}")]
    [AllowAnonymous]
    public ActionResult Hls([FromRoute] string id, [FromRoute] string file)
    {
        HlsStream? hls = _media.Hls(id);
        if (hls == null)
        {
            LogHlsRequest(id, file + " of a stream that has stopped");
            return NotFound();
        }

        if (file == "index.m3u8")
        {
            Response.Headers.CacheControl = "no-cache, no-store";
            string playlist = hls.Playlist();
            if (hls.PlaylistRequests == 1)
            {
                LogHlsRequest(id, "the playlist");
            }

            return Content(playlist, "application/vnd.apple.mpegurl");
        }

        if (file == "master.m3u8")
        {
            Response.Headers.CacheControl = "no-cache, no-store";
            string? master = hls.MasterPlaylist();
            hls.MasterAsked();
            LogHlsRequest(id, "the master playlist" + (master == null ? " (not there)" : " (" + hls.Codecs + ")"));
            return master != null ? Content(master, "application/vnd.apple.mpegurl") : NotFound();
        }

        if (file == "init.mp4")
        {
            byte[]? init = hls.Init;
            if (hls.InitRequests == 1)
            {
                LogHlsRequest(id, "the init segment" + (init == null ? " (not there)" : $" ({init.Length} bytes)"));
            }

            return init != null ? File(init, "video/mp4", enableRangeProcessing: true) : NotFound();
        }

        // For the page: a player that keeps asking for the same segment can't play the stream, and won't say so
        // for a long time; and one still receiving a segment is on a slow connection, not a broken stream.
        if (file == "state")
        {
            Response.Headers.CacheControl = "no-cache, no-store";
            (double from, double until) = hls.Kept;
            return Content(new JsonObject { ["from"] = from, ["until"] = until, ["repeats"] = hls.Repeats, ["ts"] = hls.Ts, ["sending"] = hls.Sending, ["more"] = hls.More, ["made"] = hls.Count, ["asked"] = hls.Requests, ["playlists"] = hls.PlaylistRequests, ["segments"] = hls.SegmentRequests, ["sinceMaster"] = hls.SinceMaster, ["idle"] = hls.Idle.TotalSeconds }.ToJsonString(), MediaTypeNames.Application.Json);
        }

        string extension = hls.Extension;
        if (file.EndsWith(extension, StringComparison.Ordinal)
            && int.TryParse(file.AsSpan(0, file.Length - extension.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int n))
        {
            string? path = hls.SegmentPath(n);
            int repeats = hls.Repeats;
            if (hls.SegmentRequests == 1 || path == null || repeats is 10 or 100)
            {
                LogHlsRequest(id, "segment " + file + (path == null ? " (not there)" : repeats > 1 ? $" for the {repeats}th time in a row: it can't play it" : string.Empty));
            }

            if (path == null)
            {
                return NotFound();
            }

            hls.BeginSend();
            Response.OnCompleted(() =>
            {
                hls.EndSend();
                return Task.CompletedTask;
            });
            return PhysicalFile(path, hls.Ts ? "video/mp2t" : "video/mp4", enableRangeProcessing: true);
        }

        LogHlsRequest(id, "an unknown file " + file);
        return NotFound();
    }

    /// <summary>Logs the player's first requests of an HLS stream, and failed ones: what it asks for, and as what.</summary>
    private void LogHlsRequest(string id, string what)
    {
        string range = Request.Headers.Range.ToString();
        _log.LogInformation(
            "AIO Stream: HLS {Id} player asked for {What}{Range} ({Agent})",
            id.Length > 6 ? id[..6] : id,
            what,
            range.Length > 0 ? ", " + range : string.Empty,
            Request.Headers.UserAgent.ToString());
    }

    /// <summary>Stops an HLS stream: the page moved on or closed the player.</summary>
    [HttpPost("Hls/{id}/Stop")]
    [AllowAnonymous]
    public ActionResult HlsStop([FromRoute] string id)
    {
        _media.StopHls(id);
        return NoContent();
    }

    /// <summary>The bitrate limit for a remux: the page may ask for less (a user's own limit), never for more than this connection allows.</summary>
    private long RemuxBitrate(long? asked)
    {
        long limit = BitrateLimit();
        if (asked is > 0 && (limit == 0 || asked < limit))
        {
            limit = Math.Max(300_000, asked.Value);
        }

        return limit;
    }

    /// <summary>
    /// One of the file's own subtitle tracks, as WebVTT streamed from <paramref name="t"/> (PGS as
    /// "NOTE pgs" blocks, see <see cref="SupCues"/>). With
    /// <paramref name="d"/> the response ends instead of following playback: only <paramref name="d"/>
    /// seconds of the file, or for a remux what it has written so far. The page asks for that when
    /// something between it and the server holds streamed responses back.
    /// </summary>
    [HttpGet("EmbeddedSub/{ticket}")]
    [AllowAnonymous]
    public async Task EmbeddedSubtitle([FromRoute] string ticket, [FromQuery] int s, [FromQuery] double t, [FromQuery] string? p, [FromQuery] double? r, [FromQuery] double? d, CancellationToken ct)
    {
        StreamTicket? st = _tickets.Get(ticket);
        if (st == null || st.IsSubtitle || !_media.HasFfmpeg)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        string? player = PlayerId(p);
        try
        {
            if (d is not > 0)
            {
                // The header right away, before ffmpeg or the remux has anything: a page that receives
                // nothing at all can then tell that a proxy on the way is holding the stream back.
                MediaTools.NoBuffering(Response, MediaTools.CueStreamType);
                await Response.WriteAsync("WEBVTT\n\n", ct).ConfigureAwait(false);
                await Response.Body.FlushAsync(ct).ConfigureAwait(false);
            }

            // Repackaged playback: the page's remux writes the subtitles; read them from there.
            if (player != null && r is double remuxStart && double.IsFinite(remuxStart))
            {
                PlaybackSession? session = await _media.WaitForSessionAsync(player, st.Id, remuxStart, ct).ConfigureAwait(false);
                if (session != null && session.SubtitleFiles.ContainsKey(s))
                {
                    await _media.TailSubtitleAsync(session, s, Response, d is > 0, ct).ConfigureAwait(false);
                    return;
                }
            }

            double? length = d is double w && double.IsFinite(w) && w > 0 ? Math.Min(w, 600) : null;
            await _media.ExtractSubtitleAsync(st, Response, s, double.IsFinite(t) ? Math.Max(0, t) : 0, length, player, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            if (!Response.HasStarted)
            {
                Response.StatusCode = StatusCodes.Status502BadGateway;
            }
        }
        catch (OperationCanceledException)
        {
            // The page closed or moved on.
        }
    }

    // ---------------------------------------------------------------- subtitles read from the file's index

    /// <summary>
    /// Subtitle track <paramref name="s"/> of a Matroska file, when its lines can be read straight from the
    /// file's index (see <see cref="MkvSubtitles"/>): its kind, ASS header and length. Otherwise
    /// <c>{"indexed":false}</c>, and the page reads it with ffmpeg (<see cref="EmbeddedSubtitle"/>).
    /// </summary>
    [HttpGet("SubTrack/{ticket}")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> SubTrack([FromRoute] string ticket, [FromQuery] int s, CancellationToken ct)
    {
        StreamTicket? st = _tickets.Get(ticket);
        if (st == null || st.IsSubtitle)
        {
            return NotFound();
        }

        SubTrack? track = await _mkv.TrackAsync(st, s, ProbedSubtitleCodec(st, s), ct).ConfigureAwait(false);
        Response.Headers.CacheControl = "no-store";
        if (track == null)
        {
            return Content("{\"indexed\":false}", MediaTypeNames.Application.Json);
        }

        return Content(
            JsonSerializer.Serialize(new { indexed = true, kind = track.Kind, header = track.Header, count = track.Count, end = track.LastMs, spans = track.Spans }),
            MediaTypeNames.Application.Json);
    }

    /// <summary>The lines of subtitle track <paramref name="s"/> that start between <paramref name="from"/> and <paramref name="to"/> (ms).</summary>
    [HttpGet("SubLines/{ticket}")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> SubLines([FromRoute] string ticket, [FromQuery] int s, [FromQuery] long from, [FromQuery] long to, [FromQuery] int over, [FromQuery] int bg, CancellationToken ct)
    {
        StreamTicket? st = _tickets.Get(ticket);
        if (st == null || st.IsSubtitle)
        {
            return NotFound();
        }

        from = Math.Max(0, from);
        to = Math.Clamp(to, from, from + (15 * 60 * 1000));
        SubTrack? track = await _mkv.TrackAsync(st, s, null, ct).ConfigureAwait(false);
        if (track == null)
        {
            return NotFound();
        }

        List<SubLine> lines;
        int missing;
        try
        {
            (lines, missing) = await _mkv.LinesAsync(st, track, from, to, over == 1, bg == 1, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The page moved on (a seek) and dropped this request: nothing to answer or log.
            return new EmptyResult();
        }

        // PGS display sets go as base64: the page decodes and draws their pictures itself.
        Response.Headers.CacheControl = "no-store";
        return Content(
            JsonSerializer.Serialize(new { lines = lines.Select(l => new object[] { l.StartMs, l.DurationMs, l.Data != null ? Convert.ToBase64String(l.Data) : l.Text }), missing }),
            MediaTypeNames.Application.Json);
    }

    /// <summary>The fonts attached to the file, by the names an ASS script may ask for.</summary>
    [HttpGet("SubFonts/{ticket}")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> SubFonts([FromRoute] string ticket, CancellationToken ct)
    {
        StreamTicket? st = _tickets.Get(ticket);
        if (st == null || st.IsSubtitle)
        {
            return NotFound();
        }

        FontSet? fonts = await _mkv.FontsAsync(st, ct).ConfigureAwait(false);
        Response.Headers.CacheControl = "no-store";
        return Content(
            JsonSerializer.Serialize(new { hashes = fonts?.Hashes, faces = (fonts?.Faces ?? []).Select(f => new { file = f.File, family = f.Family, names = f.Names, weight = f.Weight, italic = f.Italic }) }),
            MediaTypeNames.Application.Json);
    }

    /// <summary>
    /// One of those fonts, by its hash. A release's episodes mostly share theirs, so the address names the font, not the
    /// file it's in: the browser keeps it for all of them.
    /// </summary>
    [HttpGet("Font/{hash}")]
    [AllowAnonymous]
    public async Task<ActionResult> Font([FromRoute] string hash, CancellationToken ct)
    {
        bool gzip = Request.Headers.AcceptEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase);
        if (await _mkv.FontAsync(hash, gzip, ct).ConfigureAwait(false) is not { } font)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "private, max-age=31536000, immutable";
        Response.Headers.Vary = "Accept-Encoding";
        if (font.Gzip)
        {
            Response.Headers.ContentEncoding = "gzip";
        }

        return File(font.Data, "font/ttf");
    }

    /// <summary>The bundled ASS renderer (JASSUB: libass for the browser), see Web/jassub.</summary>
    [HttpGet("Jassub/{name}")]
    [AllowAnonymous]
    public ActionResult Jassub([FromRoute] string name)
    {
        string? type = name switch
        {
            "jassub.js" or "jassub-worker.js" or "jassub-wasm.js" => "text/javascript; charset=utf-8",
            "jassub-worker.wasm" => "application/wasm",
            "default.woff2" => "font/woff2",
            _ => null,
        };
        Stream? stream = type == null ? null : typeof(StreamController).Assembly.GetManifestResourceStream("jassub/" + name);
        if (stream == null)
        {
            return NotFound();
        }

        // Addressed with the version (?v=), so it can be kept.
        Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        return File(stream, type!);
    }

    /// <summary>The bundled JASSUB version: the page asks for its files with it, so an update isn't served from cache.</summary>
    // The bundled version plus our patch level (see tools/build-jassub.sh); also the files' cache key.
    private const string JassubVersion = "2.5.38.1";

    private static string? ProbedSubtitleCodec(StreamTicket st, int index)
    {
        if (st.Probe == null)
        {
            return null;
        }

        try
        {
            return (JsonNode.Parse(st.Probe)?["subs"] as JsonArray)?.OfType<JsonObject>()
                .FirstOrDefault(x => x["index"]?.GetValue<int>() == index)?["codec"]?.GetValue<string>();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The bitrate limit for this request, in bits per second (0 = none): the plugin's local or internet
    /// setting, with Jellyfin's "Internet streaming bitrate limit" when the internet one is left at 0.
    /// </summary>
    private long BitrateLimit()
    {
        PluginConfiguration c = Plugin.Settings;
        if (_server.IsLocal(HttpContext))
        {
            return (long)(Math.Max(0, c.LocalBitrateMbps) * 1_000_000);
        }

        return c.InternetBitrateMbps > 0 ? (long)(c.InternetBitrateMbps * 1_000_000) : _server.InternetBitrateLimit;
    }

    /// <summary>The page's random player id (letters, digits, dashes), or null.</summary>
    private static string? PlayerId(string? p)
        => !string.IsNullOrEmpty(p) && p.Length <= 64 && p.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-') ? p : null;

    /// <summary>An addon subtitle file, converted to WebVTT.</summary>
    [HttpGet("Sub/{ticket}")]
    [AllowAnonymous]
    public async Task<ActionResult> AddonSubtitle([FromRoute] string ticket, CancellationToken ct)
    {
        StreamTicket? st = _tickets.Get(ticket);
        if (st == null || !st.IsSubtitle)
        {
            return NotFound();
        }

        try
        {
            string? vtt = await _media.ConvertSubtitleAsync(st, ct).ConfigureAwait(false);
            return vtt == null ? StatusCode(StatusCodes.Status502BadGateway) : Content(vtt, "text/vtt; charset=utf-8");
        }
        catch (HttpRequestException)
        {
            return StatusCode(StatusCodes.Status502BadGateway);
        }
    }

    // ---------------------------------------------------------------- admin

    /// <summary>Settings page "Test": loads a manifest URL (the typed one, or the saved one) and lists its catalogs.</summary>
    [HttpPost("Test")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> Test([FromBody] TestRequest? body, CancellationToken ct)
    {
        string url = string.IsNullOrWhiteSpace(body?.ManifestUrl) ? Plugin.Settings.ManifestUrl : body!.ManifestUrl!;
        (bool ok, string message, JsonObject? manifest) = await AioClient.TestAsync(url, ct).ConfigureAwait(false);
        _aio.ClearCache();
        var result = new JsonObject
        {
            ["ok"] = ok,
            ["message"] = message,
            ["ffmpeg"] = _media.HasFfmpeg,
            ["ffprobe"] = _media.HasFfprobe,
            ["hardware"] = _server.Hardware?.Type,
        };
        if (manifest != null)
        {
            result["name"] = manifest["name"]?.DeepClone();
            result["version"] = manifest["version"]?.DeepClone();
            result["catalogs"] = Catalogs(manifest);
            result["resources"] = Resources(manifest);
        }

        return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
    }

    public sealed class TestRequest
    {
        public string? ManifestUrl { get; set; }
    }

    // ---------------------------------------------------------------- helpers

    private bool Forbidden() => Plugin.Settings.AdminOnly && !User.IsInRole("Administrator");

    private async Task<ActionResult> Addon(Func<Task<JsonObject>> work)
    {
        if (Forbidden())
        {
            return Forbid();
        }

        try
        {
            JsonObject result = await work().ConfigureAwait(false);
            return Content(result.ToJsonString(), MediaTypeNames.Application.Json);
        }
        catch (AddonNotConfiguredException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (AddonUnavailableException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private void AddSubtitle(JsonArray into, JsonObject sub)
    {
        string? url = Str(sub["url"]);
        if (!TicketStore.IsHttp(url))
        {
            return;
        }

        StreamTicket ticket = _tickets.Create(url!, null, null, isSubtitle: true, lang: Str(sub["lang"]));
        if (into.OfType<JsonObject>().Any(x => Str(x["ticket"]) == ticket.Id))
        {
            return;
        }

        into.Add(new JsonObject
        {
            ["ticket"] = ticket.Id,
            ["lang"] = Str(sub["lang"]) ?? string.Empty,
            ["label"] = Str(sub["label"]) ?? Str(sub["id"]) ?? string.Empty,
        });
    }

    /// <summary>The manifest's catalogs: which can be browsed without input and which can search.</summary>
    /// <summary>The Anime Calendar plugin's page when that plugin is loaded (the sidebar links to it), else null.</summary>
    private static string? CalendarPath()
        => AppDomain.CurrentDomain.GetAssemblies().Any(a => string.Equals(a.GetName().Name, "Jellyfin.Plugin.AnimeCalendar", StringComparison.Ordinal))
            ? "/AnimeCalendar/Calendar"
            : null;

    private static JsonArray Catalogs(JsonObject? manifest)
    {
        var list = new JsonArray();
        foreach (JsonObject c in (manifest?["catalogs"] as JsonArray ?? []).OfType<JsonObject>())
        {
            string? type = Str(c["type"]);
            string? id = Str(c["id"]);
            if (type == null || id == null)
            {
                continue;
            }

            bool searchable = false, required = false, skip = false;
            var genres = new JsonArray();
            foreach (JsonObject e in (c["extra"] as JsonArray ?? []).OfType<JsonObject>())
            {
                string? name = Str(e["name"]);
                bool isRequired = e["isRequired"]?.GetValueKind() == JsonValueKind.True;
                searchable |= name == "search";
                skip |= name == "skip";
                if (name == "genre")
                {
                    foreach (JsonNode? g in e["options"] as JsonArray ?? [])
                    {
                        if (Str(g) is { } gs)
                        {
                            genres.Add(gs);
                        }
                    }
                }

                required |= isRequired && name != "skip";
            }

            // Older manifests list required / supported extras as plain name arrays.
            foreach (JsonNode? n in c["extraRequired"] as JsonArray ?? [])
            {
                required |= Str(n) is { } r && r != "skip";
            }

            foreach (JsonNode? n in c["extraSupported"] as JsonArray ?? [])
            {
                searchable |= Str(n) == "search";
                skip |= Str(n) == "skip";
            }

            // A catalog that needs "search" is a search catalog; one that needs anything else can't be browsed.
            bool searchOnly = required && searchable;
            list.Add(new JsonObject
            {
                ["type"] = type,
                ["id"] = id,
                ["name"] = Str(c["name"]) ?? id,
                ["searchable"] = searchable,
                ["browsable"] = !required,
                ["searchOnly"] = searchOnly,
                ["paged"] = skip,
                ["genres"] = genres,
            });
        }

        return list;
    }

    private static JsonArray Resources(JsonObject? manifest)
    {
        var list = new JsonArray();
        foreach (JsonNode? r in manifest?["resources"] as JsonArray ?? [])
        {
            string? name = r is JsonObject o ? Str(o["name"]) : Str(r);
            if (name != null && !list.Any(x => Str(x) == name))
            {
                list.Add(name);
            }
        }

        return list;
    }

    private static string? Str(JsonNode? node)
        => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static double? Num(JsonNode? node)
    {
        if (node is not JsonValue v)
        {
            return null;
        }

        return v.GetValueKind() switch
        {
            JsonValueKind.Number => v.GetValue<double>(),
            JsonValueKind.String when double.TryParse(v.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) => d,
            _ => null,
        };
    }

    private static string GuessType(string name)
    {
        string ext = Path.GetExtension(new string(name.TakeWhile(ch => ch != '?').ToArray())).ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mkv" => "video/x-matroska",
            ".mov" => "video/quicktime",
            ".avi" => "video/x-msvideo",
            ".ts" or ".m2ts" => "video/mp2t",
            _ => "application/octet-stream",
        };
    }

    private static string? Resource(string name)
    {
        Assembly assembly = typeof(StreamController).Assembly;
        using Stream? stream = assembly.GetManifestResourceStream($"{typeof(Plugin).Namespace}.Configuration.{name}");
        if (stream == null)
        {
            return null;
        }

        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }
}
