using Jellyfin.Plugin.Emby.Channels;
using Jellyfin.Plugin.Emby.Filters;
using Jellyfin.Plugin.Emby.Providers;
using Jellyfin.Plugin.Emby.Services;
using Jellyfin.Plugin.Emby.Virtual;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Emby;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpContextAccessor();
        serviceCollection.AddHttpClient("Emby");
        serviceCollection.AddSingleton<EmbyMultiServerCoordinator>();
        serviceCollection.AddSingleton<EmbyTransferService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<EmbyTransferService>());
        serviceCollection.AddSingleton<EmbyNewznabIndexerService>();
        serviceCollection.AddSingleton<EmbyDownloadEmulationService>();
        serviceCollection.AddSingleton<EmbyRcloneMigrationService>();
        serviceCollection.AddSingleton<EmbyStoragePathResolver>();
        serviceCollection.AddSingleton<IMediaSegmentProvider, EmbyMediaSegmentProvider>();
        serviceCollection.AddSingleton<EmbyVirtualStore>();
        serviceCollection.AddHostedService<EmbyStartupService>();
        serviceCollection.AddHostedService<EmbyHomeSectionsService>();
        serviceCollection.AddSingleton<IChannel, EmbyChannel>();
        serviceCollection.AddSingleton<EmbyMediaSourceProvider>();
        serviceCollection.AddSingleton<IMediaSourceProvider>(sp => sp.GetRequiredService<EmbyMediaSourceProvider>());
        serviceCollection.AddSingleton<IExternalUrlProvider, EmbyExternalUrlProvider>();
        serviceCollection.AddSingleton<EmbyVirtualActionFilter>();
        serviceCollection.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options =>
        {
            options.Filters.AddService<EmbyVirtualActionFilter>();
        });
    }
}
