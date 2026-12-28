using System.Globalization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.AioStream;

/// <summary>A hardware video encoder: Jellyfin's acceleration type ("nvenc", "qsv"...) and its device, if any.</summary>
public sealed record HardwareChoice(string Type, string? Device);

/// <summary>The parts of Jellyfin's own settings the plugin follows.</summary>
public interface IServerSettings
{
    /// <summary>Jellyfin's hardware acceleration, when it's on with hardware encoding and ffmpeg has the encoder.</summary>
    HardwareChoice? Hardware { get; }

    /// <summary>Whether Jellyfin's ffmpeg has a filter.</summary>
    bool HasFilter(string name);

    /// <summary>Jellyfin's "Internet streaming bitrate limit", in bits per second (0 = none).</summary>
    long InternetBitrateLimit { get; }

    /// <summary>Whether the request comes from the local network, as Jellyfin's networking settings define it.</summary>
    bool IsLocal(HttpContext context);

    /// <summary>The network the viewer is on (see <see cref="ViewerNetwork"/>).</summary>
    ViewerNetwork NetworkOf(HttpContext context, string salt);
}

public sealed class JellyfinServerSettings : IServerSettings
{
    private readonly IServerConfigurationManager _config;
    private readonly INetworkManager _network;
    private readonly IMediaEncoder _encoder;

    public JellyfinServerSettings(IServerConfigurationManager config, INetworkManager network, IMediaEncoder encoder)
    {
        _config = config;
        _network = network;
        _encoder = encoder;
    }

    public HardwareChoice? Hardware
    {
        get
        {
            var options = _config.GetEncodingOptions();
            if (!options.EnableHardwareEncoding || options.HardwareAccelerationType == HardwareAccelerationType.none)
            {
                return null;
            }

            string type = options.HardwareAccelerationType.ToString().ToLowerInvariant();
            string? encoder = VideoEncoders.EncoderName(type);
            if (encoder == null || !_encoder.SupportsEncoder(encoder))
            {
                return null;
            }

            string? device = type switch
            {
                "vaapi" => options.VaapiDevice,
                "qsv" => options.QsvDevice,
                _ => null,
            };
            return new HardwareChoice(type, string.IsNullOrWhiteSpace(device) ? null : device);
        }
    }

    public bool HasFilter(string name) => _encoder.SupportsFilter(name);

    public long InternetBitrateLimit => Math.Max(0, _config.Configuration.RemoteClientBitrateLimit);

    public bool IsLocal(HttpContext context) => _network.IsInLocalNetwork(context.GetNormalizedRemoteIP());

    public ViewerNetwork NetworkOf(HttpContext context, string salt)
    {
        IHeaderDictionary headers = context.Request.Headers;
        return ViewerNetwork.Of(
            context.Connection.RemoteIpAddress,
            headers["CF-Connecting-IP"].ToString(),
            headers["X-Forwarded-For"].ToString(),
            headers["X-Real-IP"].ToString(),
            _network.IsInLocalNetwork,
            salt);
    }
}

/// <summary>ffmpeg arguments for converting video to H.264, on the CPU or a hardware encoder.</summary>
public static class VideoEncoders
{
    /// <summary>ffmpeg's H.264 encoder for a Jellyfin acceleration type, or null when the plugin doesn't use it.</summary>
    public static string? EncoderName(string type) => type switch
    {
        "nvenc" => "h264_nvenc",
        "qsv" => "h264_qsv",
        "vaapi" => "h264_vaapi",
        "amf" => "h264_amf",
        "videotoolbox" => "h264_videotoolbox",
        _ => null,
    };

    /// <summary>Output height for a bitrate: low limits look better smaller than blocky at full size.</summary>
    public static int HeightFor(int maxHeight, long videoBitrate)
    {
        int height = Math.Clamp(maxHeight, 360, 2160);
        if (videoBitrate > 0 && videoBitrate < 1_200_000)
        {
            return Math.Min(height, 480);
        }

        return videoBitrate > 0 && videoBitrate < 2_500_000 ? Math.Min(height, 720) : height;
    }

    /// <summary>
    /// Output height for a quality the viewer picked (720 for 720p...). Qualities are named after 16:9 pictures, so a
    /// wide film counts by its width: 1920x800 is 1080p, and its 720p is 534 high (1282x534), not 720.
    /// </summary>
    public static int FitHeight(int quality, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return quality;
        }

        double full = Math.Max(height, width * 9 / 16.0);
        return (int)Math.Round(height * quality / full / 2) * 2;   // encoders need an even height
    }

    /// <summary>
    /// The filter that turns HDR into the SDR that H.264 is shown as: converted without it, HDR looks washed out. Null for
    /// SDR, and for an ffmpeg without Jellyfin's tonemapx. That makes HLG much too dark, so it's turned into PQ first.
    /// </summary>
    /// <param name="range">"PQ" (HDR10 and most Dolby Vision) or "HLG"; anything else is SDR.</param>
    public static string? ToneMap(string? range, bool hasToneMapX, bool hasZscale)
    {
        const string Map = "tonemapx=tonemap=bt2390:desat=0:t=bt709:m=bt709:p=bt709:format=yuv420p";
        const string HlgToPq = "zscale=t=linear:m=gbr:npl=203,format=gbrpf32le,zscale=p=2020:t=smpte2084:m=2020_ncl:r=tv:npl=203,format=yuv420p10le,";
        return !hasToneMapX || range is not ("PQ" or "HLG") ? null : range == "HLG" && hasZscale ? HlgToPq + Map : Map;
    }

    /// <summary>
    /// Arguments placed before the input (hardware device set-up) and the video output arguments.
    /// Decoding stays on the CPU: anime's 10-bit H.264 has no hardware decoder anywhere, and it keeps one
    /// path that works for every source. <paramref name="videoBitrate"/> 0 means high quality, no cap.
    /// </summary>
    /// <param name="toneMap">See <see cref="ToneMap"/>; done after scaling, which leaves fewer pixels to map.</param>
    public static (List<string> Global, List<string> Output, string Name) Build(HardwareChoice? hw, int height, long videoBitrate, string? toneMap = null)
    {
        string scale = $"scale=-2:'min({height.ToString(CultureInfo.InvariantCulture)},ih)'" + (toneMap == null ? string.Empty : "," + toneMap);
        long cap = videoBitrate > 0 ? videoBitrate : 15_000_000;
        string rate = Mbps(cap);
        string buffer = Mbps(cap * 2);
        string target = Mbps(videoBitrate > 0 ? videoBitrate : 8_000_000);
        var keyframes = new List<string> { "-force_key_frames", "expr:gte(t,n_forced*3)" };
        var global = new List<string>();
        var output = new List<string>();

        switch (hw?.Type)
        {
            case "nvenc":
                output.AddRange(["-vf", scale + ",format=yuv420p", "-c:v", "h264_nvenc", "-preset", "p4", "-profile:v", "high",
                    "-rc", "vbr", "-cq", videoBitrate > 0 ? "25" : "21", "-b:v", target, "-maxrate", rate, "-bufsize", buffer, "-g", "90", "-forced-idr", "1"]);
                break;
            case "qsv":
                if (OperatingSystem.IsWindows())
                {
                    global.AddRange(["-init_hw_device", "qsv=qs", "-filter_hw_device", "qs"]);
                }
                else
                {
                    global.AddRange(["-init_hw_device", "vaapi=va:" + (hw.Device ?? "/dev/dri/renderD128"), "-init_hw_device", "qsv=qs@va", "-filter_hw_device", "qs"]);
                }

                output.AddRange(["-vf", scale + ",format=nv12,hwupload=extra_hw_frames=64", "-c:v", "h264_qsv", "-preset", "veryfast",
                    "-profile:v", "high", "-look_ahead", "0", "-b:v", target, "-maxrate", rate, "-bufsize", buffer, "-g", "90"]);
                break;
            case "vaapi":
                global.AddRange(["-vaapi_device", hw.Device ?? "/dev/dri/renderD128"]);
                output.AddRange(["-vf", scale + ",format=nv12,hwupload", "-c:v", "h264_vaapi", "-profile:v", "high",
                    "-rc_mode", "VBR", "-b:v", target, "-maxrate", rate, "-bufsize", buffer, "-g", "90"]);
                break;
            case "amf":
                output.AddRange(["-vf", scale + ",format=nv12", "-c:v", "h264_amf", "-usage", "transcoding", "-quality", "speed",
                    "-profile:v", "high", "-rc", "vbr_peak", "-b:v", target, "-maxrate", rate, "-bufsize", buffer, "-g", "90"]);
                break;
            case "videotoolbox":
                output.AddRange(["-vf", scale + ",format=yuv420p", "-c:v", "h264_videotoolbox", "-realtime", "1", "-profile:v", "high",
                    "-b:v", target, "-maxrate", rate, "-bufsize", buffer, "-g", "90"]);
                break;
            default:
                output.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", videoBitrate > 0 ? "23" : "21",
                    "-maxrate", rate, "-bufsize", buffer, "-profile:v", "high", "-pix_fmt", "yuv420p", "-vf", scale]);
                hw = null;
                break;
        }

        output.AddRange(keyframes);
        return (global, output, hw == null ? "libx264" : EncoderName(hw.Type)!);
    }

    private static string Mbps(long bitsPerSecond) => (bitsPerSecond / 1000).ToString(CultureInfo.InvariantCulture) + "k";
}
