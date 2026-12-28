using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.AioStream;

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// The AIOStreams manifest URL (…/manifest.json). It carries the AIOStreams config, debrid keys
    /// included, so it never leaves the server: browsers only ever see the plugin's own endpoints.
    /// </summary>
    public string ManifestUrl { get; set; } = string.Empty;

    /// <summary>Only administrators see the button and can use the page.</summary>
    public bool AdminOnly { get; set; }

    /// <summary>Add the button to Jellyfin's web client through the File Transformation plugin.</summary>
    public bool InjectButton { get; set; } = true;

    /// <summary>Show the button on every page instead of the home page only.</summary>
    public bool ButtonEverywhere { get; set; }

    /// <summary>
    /// Play streams through the server (one IP for the debrid service, no links handed to browsers).
    /// Off: browsers play the links themselves, which only works for browser-friendly files.
    /// </summary>
    public bool ProxyStreams { get; set; } = true;

    /// <summary>Repackage files browsers can't open (MKV, AC3/DTS/TrueHD audio) with ffmpeg.</summary>
    public bool AllowRemux { get; set; } = true;

    /// <summary>Convert video browsers can't decode (10-bit H.264, HEVC where unsupported). CPU heavy.</summary>
    public bool AllowVideoTranscode { get; set; } = true;

    /// <summary>Largest height video is scaled to when it has to be converted.</summary>
    public int MaxTranscodeHeight { get; set; } = 1080;

    /// <summary>
    /// Most viewers to convert video for at once (0 = no limit). Past it, one who picked a lower quality gets the
    /// original, and one whose browser needs converting is asked to wait.
    /// </summary>
    public int MaxConversions { get; set; } = 3;

    /// <summary>
    /// Convert video with the hardware acceleration chosen in Jellyfin (Dashboard > Playback > Transcoding),
    /// falling back to the CPU when it doesn't work.
    /// </summary>
    public bool UseHardwareEncoding { get; set; } = true;

    /// <summary>Bitrate limit for viewers on the local network, in Mbps (0 = none).</summary>
    public double LocalBitrateMbps { get; set; }

    /// <summary>
    /// Bitrate limit for viewers outside the local network, in Mbps. 0 follows Jellyfin's "Internet streaming
    /// bitrate limit" (and each user's own limit). Files above the limit are converted down to it.
    /// </summary>
    public double InternetBitrateMbps { get; set; }

    /// <summary>How long catalogs and title details are reused.</summary>
    public int CacheMinutes { get; set; } = 30;

    /// <summary>How long to wait for AIOStreams before giving up on a request.</summary>
    public int AddonTimeoutSeconds { get; set; } = 30;

    /// <summary>Most catalog rows on the Stream home view.</summary>
    public int HomeRows { get; set; } = 12;

    /// <summary>
    /// The AniList API client (anilist.co/settings/developer) people connect their AniList account through, so what
    /// they watch updates their list. Both empty: no AniList button.
    /// </summary>
    public string AniListClientId { get; set; } = string.Empty;

    /// <summary>The AniList API client's secret (see <see cref="AniListClientId"/>).</summary>
    public string AniListClientSecret { get; set; } = string.Empty;
}
