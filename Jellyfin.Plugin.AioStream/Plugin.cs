using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.AioStream;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    /// <summary>The live settings, or defaults when the plugin isn't loaded (tests).</summary>
    public static PluginConfiguration Settings => Instance?.Configuration ?? TestSettings;

    /// <summary>Used only when no plugin instance exists (the local test host).</summary>
    public static PluginConfiguration TestSettings { get; set; } = new();

    public override string Name => "AIO Stream";

    public override Guid Id => Guid.Parse("c5baa53e-ecf4-480d-a78b-06452bc0e7a2");

    public override string Description => "Adds a Stream (ALPHA) button that opens a page for searching and streaming from your AIOStreams addon.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "AioStream",
            EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.configPage.html"
        };
    }
}
