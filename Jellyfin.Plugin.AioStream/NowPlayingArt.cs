using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// Artwork for what the Stream page reports as playing (see the page's reportPlayback). Those titles aren't in
/// the library, so the dashboard, and anything else that reads the session, asks Jellyfin's image address for an
/// item ID only this plugin made up: this answers those with a redirect to the title's poster, and leaves every
/// other image request to Jellyfin.
/// </summary>
public sealed partial class NowPlayingArt : IStartupFilter
{
    private const int MaxIds = 10000;

    private readonly ConcurrentDictionary<Guid, (string Type, string Id)> _titles = new();
    private readonly AioClient _aio;

    public NowPlayingArt(AioClient aio)
    {
        _aio = aio;
    }

    /// <summary>The same IDs every time for the same episode (or movie) and its show.</summary>
    public (Guid Item, Guid Series) Register(string type, string id, string? video)
    {
        if (_titles.Count > MaxIds)
        {
            _titles.Clear();   // shortcut: forgets artwork for sessions from before; only after 10000 titles played
        }

        Guid series = IdFor(type + "|" + id), item = string.IsNullOrEmpty(video) ? series : IdFor(type + "|" + id + "|" + video);
        _titles[series] = (type, id);
        _titles[item] = (type, id);
        return (item, series);
    }

    private static Guid IdFor(string text) => new(MD5.HashData(Encoding.UTF8.GetBytes("aiostream|" + text)));

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextStep) =>
        {
            if (!await TryServeAsync(context).ConfigureAwait(false))
            {
                await nextStep(context).ConfigureAwait(false);
            }
        });
        next(app);
    };

    private async Task<bool> TryServeAsync(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            return false;
        }

        Match m = ImagePath().Match(context.Request.Path.Value ?? string.Empty);
        if (!m.Success || !Guid.TryParse(m.Groups[1].Value, out Guid key) || !_titles.TryGetValue(key, out var title))
        {
            return false;
        }

        string? url = null;
        try
        {
            JsonObject? meta = (await _aio.GetMetaAsync(title.Type, title.Id, context.RequestAborted).ConfigureAwait(false))?["meta"] as JsonObject;
            string? poster = (string?)meta?["poster"], background = (string?)meta?["background"];
            url = string.Equals(m.Groups[2].Value, "Primary", StringComparison.OrdinalIgnoreCase) ? poster ?? background : background ?? poster;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // no artwork then
        }

        if (TicketStore.IsHttp(url))
        {
            context.Response.Headers.CacheControl = "public, max-age=86400";
            context.Response.Redirect(url!);
        }
        else
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        }

        return true;
    }

    [GeneratedRegex(@"/Items/([0-9a-fA-F]{32}|[0-9a-fA-F-]{36})/Images/(Primary|Backdrop|Thumb)(?:/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ImagePath();
}
