using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// Each Jellyfin user's AniList account, so what they watch on the Stream page updates their AniList list.
///
/// Connecting is AniList's OAuth code flow through the API client the admin registered (settings page): the page
/// asks for a sign-in link (<see cref="StartUrl"/>), AniList sends the browser back to the callback, and
/// <see cref="FinishAsync"/> trades the code for a token. Tokens stay on the server, in one JSON file in Jellyfin's
/// data folder; AniList's last a year and can't be refreshed, so an expired one asks the user to connect again.
/// </summary>
public sealed class AniListAccounts
{
    public const string CallbackPath = "/AioStream/AniList/Callback";

    private const string AuthorizeUrl = "https://anilist.co/api/v2/oauth/authorize";
    private const string TokenUrl = "https://anilist.co/api/v2/oauth/token";
    private const string ApiUrl = "https://graphql.anilist.co";
    private const string ViewerQuery = "query{ Viewer{ id name avatar{ medium } } }";
    private const string EntryQuery =
        "query($id:Int){ Media(id:$id,type:ANIME){ episodes title{ userPreferred } mediaListEntry{ status progress } } }";

    // started/finished are only sent when set: an explicit null would clear the dates AniList has.
    private const string SaveMutation =
        "mutation($id:Int,$progress:Int,$status:MediaListStatus,$started:FuzzyDateInput,$finished:FuzzyDateInput){ " +
        "SaveMediaListEntry(mediaId:$id,progress:$progress,status:$status,startedAt:$started,completedAt:$finished){ id } }";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(10),
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    private readonly string _file;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, (Guid User, string Redirect, DateTime Expires)> _pending = new(StringComparer.Ordinal);
    private readonly ILogger<AniListAccounts> _log;

    static AniListAccounts()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin-AioStream/1.0");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public AniListAccounts(IApplicationPaths paths, ILogger<AniListAccounts> log)
    {
        _file = Path.Combine(paths.DataPath, "aiostream", "anilist.json");
        _log = log;
    }

    /// <summary>Whether the admin set up an AniList API client: without one there's nothing to connect.</summary>
    public static bool Available =>
        !string.IsNullOrWhiteSpace(Plugin.Settings.AniListClientId) && !string.IsNullOrWhiteSpace(Plugin.Settings.AniListClientSecret);

    /// <summary>
    /// AniList's sign-in page for a user, coming back to <paramref name="redirect"/> (the callback as the browser
    /// reaches this server, which must be the address registered with AniList). Null for an address that isn't one.
    /// </summary>
    public string? StartUrl(Guid user, string? redirect)
    {
        if (!Uri.TryCreate(redirect, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https")
            || !uri.AbsolutePath.EndsWith(CallbackPath, StringComparison.OrdinalIgnoreCase) || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            return null;
        }

        foreach (var (key, pending) in _pending)
        {
            if (pending.Expires < DateTime.UtcNow)
            {
                _pending.TryRemove(key, out _);
            }
        }

        string state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _pending[state] = (user, redirect!, DateTime.UtcNow.AddMinutes(10));
        return AuthorizeUrl + "?client_id=" + Uri.EscapeDataString(Plugin.Settings.AniListClientId.Trim()) +
               "&redirect_uri=" + Uri.EscapeDataString(redirect!) + "&response_type=code&state=" + state;
    }

    /// <summary>Finishes a sign-in AniList sent back: keeps the user's token. False when it can't (denied, too late, refused).</summary>
    public async Task<bool> FinishAsync(string? state, string? code, CancellationToken ct)
    {
        if (state == null || !_pending.TryRemove(state, out var pending) || pending.Expires < DateTime.UtcNow || string.IsNullOrEmpty(code))
        {
            return false;
        }

        PluginConfiguration c = Plugin.Settings;
        var request = new JsonObject
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = c.AniListClientId.Trim(),
            ["client_secret"] = c.AniListClientSecret.Trim(),
            ["redirect_uri"] = pending.Redirect,
            ["code"] = code,
        };
        try
        {
            using var content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json");
            using HttpResponseMessage res = await Http.PostAsync(TokenUrl, content, ct).ConfigureAwait(false);
            string text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                _log.LogWarning("AIO Stream: AniList refused the sign-in ({Status}): {Body}", (int)res.StatusCode, Short(text));
                return false;
            }

            JsonNode? answer = JsonNode.Parse(text);
            string? token = answer?["access_token"]?.GetValue<string>();
            long lasts = answer?["expires_in"]?.GetValue<long>() ?? 365L * 24 * 3600;
            if (string.IsNullOrEmpty(token))
            {
                return false;
            }

            var (_, viewerAnswer) = await PostAsync(token, ViewerQuery, [], ct).ConfigureAwait(false);
            if (viewerAnswer?["data"]?["Viewer"] is not JsonObject viewer)
            {
                _log.LogWarning("AIO Stream: AniList signed in but didn't say who: {Body}", Short(viewerAnswer?.ToJsonString() ?? string.Empty));
                return false;
            }

            await WriteAsync(pending.User, new JsonObject
            {
                ["token"] = token,
                ["expires"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + lasts,
                ["id"] = viewer["id"]?.DeepClone(),
                ["name"] = viewer["name"]?.DeepClone(),
                ["avatar"] = viewer["avatar"]?["medium"]?.DeepClone(),
            }, ct).ConfigureAwait(false);
            _log.LogInformation("AIO Stream: AniList account {Name} connected", viewer["name"]?.ToString());
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            _log.LogWarning("AIO Stream: couldn't finish the AniList sign-in: {Message}", ex.Message);
            return false;
        }
    }

    /// <summary>What the page shows: { available, connected, name, avatar, expired }.</summary>
    public async Task<JsonObject> StatusAsync(Guid user, CancellationToken ct)
    {
        JsonObject? a = Available ? await ReadAsync(user, ct).ConfigureAwait(false) : null;
        return new JsonObject
        {
            ["available"] = Available,
            ["connected"] = a != null,
            ["name"] = a?["name"]?.DeepClone(),
            ["avatar"] = a?["avatar"]?.DeepClone(),
            ["expired"] = a != null && Expired(a),
        };
    }

    /// <summary>Forgets the user's account (AniList itself lists the app under Settings > Apps until revoked there).</summary>
    public Task RemoveAsync(Guid user, CancellationToken ct) => WriteAsync(user, null, ct);

    /// <summary>
    /// Records episode <paramref name="episode"/> of AniList entry <paramref name="mediaId"/> as watched on the user's
    /// list (see <see cref="AniListSave.For"/>): { result: updated | unchanged | reconnect | disconnected | error, … }.
    /// </summary>
    public async Task<JsonObject> TrackAsync(Guid user, int mediaId, int episode, CancellationToken ct)
    {
        JsonObject? a = Available ? await ReadAsync(user, ct).ConfigureAwait(false) : null;
        if (a?["token"]?.GetValue<string>() is not { Length: > 0 } token)
        {
            return new JsonObject { ["result"] = "disconnected" };
        }

        if (Expired(a))
        {
            return new JsonObject { ["result"] = "reconnect" };
        }

        try
        {
            var (status, answer) = await PostAsync(token, EntryQuery, new JsonObject { ["id"] = mediaId }, ct).ConfigureAwait(false);
            if (Unauthorized(status, answer))
            {
                return await ExpireAsync(user, a, ct).ConfigureAwait(false);
            }

            if (answer?["data"]?["Media"] is not JsonObject media)
            {
                return Failed(status, answer);
            }

            string title = media["title"]?["userPreferred"]?.ToString() ?? "Unknown title";
            JsonNode? entry = media["mediaListEntry"];
            AniListSave? save = AniListSave.For(
                entry?["status"]?.ToString(),
                entry?["progress"]?.GetValue<int>() ?? 0,
                media["episodes"]?.GetValue<int>(),
                episode);
            if (save == null)
            {
                return new JsonObject { ["result"] = "unchanged", ["title"] = title };
            }

            var variables = new JsonObject { ["id"] = mediaId, ["progress"] = save.Progress, ["status"] = save.Status };
            if (save.Started)
            {
                variables["started"] = Today();
            }

            if (save.Finished)
            {
                variables["finished"] = Today();
            }

            (status, answer) = await PostAsync(token, SaveMutation, variables, ct).ConfigureAwait(false);
            if (Unauthorized(status, answer))
            {
                return await ExpireAsync(user, a, ct).ConfigureAwait(false);
            }

            if (answer?["data"]?["SaveMediaListEntry"] == null)
            {
                return Failed(status, answer);
            }

            return new JsonObject { ["result"] = "updated", ["title"] = title, ["progress"] = save.Progress, ["status"] = save.Status };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or FormatException
                                   || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            _log.LogWarning("AIO Stream: couldn't update AniList: {Message}", ex.Message);
            return new JsonObject { ["result"] = "error", ["message"] = "AniList couldn't be reached." };
        }
    }

    private static async Task<(HttpStatusCode Status, JsonNode? Answer)> PostAsync(string token, string query, JsonObject variables, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl)
        {
            Content = new StringContent(new JsonObject { ["query"] = query, ["variables"] = variables }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage res = await Http.SendAsync(request, ct).ConfigureAwait(false);
        string text = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            return (res.StatusCode, JsonNode.Parse(text));
        }
        catch (JsonException)
        {
            return (res.StatusCode, null);
        }
    }

    /// <summary>AniList answers a revoked or expired token with 401, or with an "Invalid token" error.</summary>
    private static bool Unauthorized(HttpStatusCode status, JsonNode? answer) =>
        status == HttpStatusCode.Unauthorized
        || (answer?["errors"] as JsonArray)?.Any(e => e?["message"]?.ToString().Contains("token", StringComparison.OrdinalIgnoreCase) == true) == true;

    private static JsonObject Failed(HttpStatusCode status, JsonNode? answer)
    {
        string message = status == HttpStatusCode.TooManyRequests ? "AniList is busy, try again in a minute."
            : (answer?["errors"] as JsonArray)?.FirstOrDefault()?["message"]?.ToString() is { Length: > 0 } m ? "AniList: " + m
            : "AniList answered " + ((int)status).ToString(CultureInfo.InvariantCulture) + ".";
        return new JsonObject { ["result"] = "error", ["message"] = message };
    }

    private async Task<JsonObject> ExpireAsync(Guid user, JsonObject account, CancellationToken ct)
    {
        account["expired"] = true;
        await WriteAsync(user, account, ct).ConfigureAwait(false);
        return new JsonObject { ["result"] = "reconnect" };
    }

    private static bool Expired(JsonObject account) =>
        account["expired"]?.GetValue<bool>() == true
        || (account["expires"]?.GetValue<long>() ?? 0) < DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static JsonObject Today()
    {
        DateTime d = DateTime.Now;
        return new JsonObject { ["year"] = d.Year, ["month"] = d.Month, ["day"] = d.Day };
    }

    private static string Short(string text) => text.Length > 300 ? text[..300] : text;

    private async Task<JsonObject?> ReadAsync(Guid user, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return (await LoadAsync(ct).ConfigureAwait(false))[user.ToString("N")] as JsonObject;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Sets a user's account (null removes it).</summary>
    private async Task WriteAsync(Guid user, JsonObject? account, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            JsonObject all = await LoadAsync(ct).ConfigureAwait(false);
            if (account == null)
            {
                all.Remove(user.ToString("N"));
            }
            else
            {
                all[user.ToString("N")] = account.DeepClone();
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            string temp = _file + ".tmp";
            await File.WriteAllTextAsync(temp, all.ToJsonString(), ct).ConfigureAwait(false);
            File.Move(temp, _file, overwrite: true);   // whole or not at all
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<JsonObject> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(_file))
        {
            return [];
        }

        try
        {
            return JsonNode.Parse(await File.ReadAllTextAsync(_file, ct).ConfigureAwait(false)) as JsonObject ?? [];
        }
        catch (JsonException ex)
        {
            _log.LogWarning("AIO Stream: the AniList accounts file couldn't be read ({Message}); everyone has to connect again", ex.Message);
            return [];
        }
    }
}
