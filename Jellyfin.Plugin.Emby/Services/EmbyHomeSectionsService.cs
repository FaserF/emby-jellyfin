using System.Text.Json;
using Jellyfin.Plugin.Emby.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Services;

/// <summary>
/// Registers dynamic Emby Federation rows with the HomeScreenSections plugin via reflection.
/// </summary>
public sealed class EmbyHomeSectionsService : IHostedService
{
    private readonly ILogger<EmbyHomeSectionsService> _logger;

    public EmbyHomeSectionsService(ILogger<EmbyHomeSectionsService> logger)
    {
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (!config.EnableVirtualMode || !config.EnableHomeScreenSections)
        {
            return Task.CompletedTask;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(4000, cancellationToken).ConfigureAwait(false);
            RegisterAllSections();
        }, cancellationToken);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void RegisterAllSections()
    {
        try
        {
            var pluginType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("Jellyfin.Plugin.HomeScreenSections.PluginInterface"))
                .FirstOrDefault(t => t != null);

            var registerMethod = pluginType?.GetMethod("RegisterSection");
            var paramType = registerMethod?.GetParameters().FirstOrDefault()?.ParameterType;
            var parseMethod = paramType?.GetMethod("Parse", new[] { typeof(string) });
            if (registerMethod == null || parseMethod == null)
            {
                return;
            }

            var sections = new[]
            {
                new { Id = "EmbyLatestMovies", DisplayText = "Emby: Neueste Filme", ResultsEndpoint = "/api/embyPlugin/sections/latest-movies", Limit = 1 },
                new { Id = "EmbyLatestSeries", DisplayText = "Emby: Neueste Serien", ResultsEndpoint = "/api/embyPlugin/sections/latest-series", Limit = 1 },
                new { Id = "EmbyContinueWatching", DisplayText = "Emby: Weiteransehen", ResultsEndpoint = "/api/embyPlugin/sections/continue", Limit = 1 }
            };

            foreach (var s in sections)
            {
                var jObj = parseMethod.Invoke(null, new object[] { JsonSerializer.Serialize(s) });
                if (jObj != null)
                {
                    registerMethod.Invoke(null, new[] { jObj });
                }
            }

            _logger.LogInformation("Registered {Count} dynamic Emby HomeScreenSections", sections.Length);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not register Emby HomeScreenSections");
        }
    }
}
