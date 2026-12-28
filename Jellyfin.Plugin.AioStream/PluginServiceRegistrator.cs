using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AioStream;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddMemoryCache();
        serviceCollection.AddSingleton<AioClient>();
        serviceCollection.AddSingleton<AnimeSchedule>();
        serviceCollection.AddSingleton<TicketStore>();
        serviceCollection.AddSingleton<IFfmpegPaths, JellyfinFfmpegPaths>();
        serviceCollection.AddSingleton<IServerSettings, JellyfinServerSettings>();
        serviceCollection.AddSingleton<SourceCache>();
        serviceCollection.AddSingleton(new Conversions(TimeProvider.System));
        serviceCollection.AddSingleton<MediaTools>();
        serviceCollection.AddSingleton(s => new SubtitleStore(
            Path.Combine(s.GetRequiredService<IApplicationPaths>().CachePath, "aiostream", "subtitles"),
            s.GetRequiredService<ILogger<SubtitleStore>>()));
        serviceCollection.AddSingleton<MkvSubtitles>();
        serviceCollection.AddSingleton<UserDataStore>();
        serviceCollection.AddSingleton<AniListAccounts>();
        serviceCollection.AddSingleton<NowPlayingArt>();
        serviceCollection.AddSingleton<IStartupFilter>(s => s.GetRequiredService<NowPlayingArt>());
        serviceCollection.AddHostedService<WebInjectionService>();
    }
}
