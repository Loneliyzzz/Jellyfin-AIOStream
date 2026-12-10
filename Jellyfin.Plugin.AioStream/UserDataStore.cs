using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// What the Stream page keeps for each Jellyfin user (watch progress, track choices, subscriptions,
/// notifications, home and subtitle choices), so it follows them to every device.
///
/// One JSON file per user, in Jellyfin's data folder, holding named documents. The page reads them whole and
/// sends what it changed: entries set and removed (or a whole document, for the short lists), so two devices
/// changing different entries don't undo each other.
/// </summary>
public sealed class UserDataStore
{
    /// <summary>The documents the page may keep, and whether each is a list (else an object of entries).</summary>
    public static readonly IReadOnlyDictionary<string, bool> Documents = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["watch"] = false,
        ["tracks"] = false,
        ["subs"] = false,
        ["notes"] = false,
        ["prefs"] = false,
        ["side"] = true,
        ["recent"] = true,
    };

    /// <summary>A user's file may not grow past this: the watch list is capped by the page well below it.</summary>
    public const int MaxUserBytes = 8 * 1024 * 1024;

    private readonly string _folder;
    private readonly ILogger<UserDataStore> _log;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    public UserDataStore(IApplicationPaths paths, ILogger<UserDataStore> log)
    {
        _folder = Path.Combine(paths.DataPath, "aiostream", "users");
        _log = log;
    }

    /// <summary>All of a user's documents, as an object of document name to value ({} for a new user).</summary>
    public async Task<JsonObject> ReadAsync(Guid user, CancellationToken ct)
    {
        SemaphoreSlim gate = Gate(user);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await LoadAsync(user, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Changes one document: { "value": … } replaces it; { "set": { key: value }, "remove": [key] } changes the
    /// entries of an object document. Returns null when done, else why not.
    /// </summary>
    public async Task<string?> ChangeAsync(Guid user, string doc, JsonObject change, CancellationToken ct)
    {
        if (!Documents.TryGetValue(doc, out bool isList))
        {
            return "Unknown document.";
        }

        SemaphoreSlim gate = Gate(user);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            JsonObject all = await LoadAsync(user, ct).ConfigureAwait(false);
            if (change.TryGetPropertyValue("value", out JsonNode? value))
            {
                if (value is not (JsonArray or JsonObject) || (value is JsonArray) != isList)
                {
                    return isList ? "Expected a list." : "Expected an object.";
                }

                all[doc] = value.DeepClone();
            }
            else
            {
                if (isList)
                {
                    return "A list is replaced whole.";
                }

                if (all[doc] is not JsonObject target)
                {
                    target = [];
                    all[doc] = target;
                }

                if (change["set"] is JsonObject set)
                {
                    foreach (var (key, entry) in set)
                    {
                        target[key] = entry?.DeepClone();
                    }
                }

                if (change["remove"] is JsonArray remove)
                {
                    foreach (JsonNode? key in remove)
                    {
                        if (key?.GetValueKind() == JsonValueKind.String)
                        {
                            target.Remove(key.GetValue<string>());
                        }
                    }
                }
            }

            string json = all.ToJsonString();
            if (Encoding.UTF8.GetByteCount(json) > MaxUserBytes)
            {
                return "Too much data for one user.";
            }

            await SaveAsync(user, json, ct).ConfigureAwait(false);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    private SemaphoreSlim Gate(Guid user) => _gates.GetOrAdd(user, _ => new SemaphoreSlim(1, 1));

    private string FileOf(Guid user) => Path.Combine(_folder, user.ToString("N") + ".json");

    private async Task<JsonObject> LoadAsync(Guid user, CancellationToken ct)
    {
        string path = FileOf(user);
        if (!File.Exists(path))
        {
            return [];
        }

        string text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        try
        {
            return JsonNode.Parse(text) as JsonObject ?? [];
        }
        catch (JsonException ex)
        {
            // Kept aside rather than lost, and started afresh.
            string aside = path + ".broken-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
            File.Move(path, aside, overwrite: true);
            _log.LogWarning("AIO Stream: a user's saved data couldn't be read ({Message}); moved to {Path}", ex.Message, aside);
            return [];
        }
    }

    private async Task SaveAsync(Guid user, string json, CancellationToken ct)
    {
        Directory.CreateDirectory(_folder);
        string path = FileOf(user), temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, json, ct).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);   // whole or not at all
    }
}
