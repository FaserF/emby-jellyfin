using Jellyfin.Plugin.Emby.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.ScheduledTasks;

/// <summary>
/// Manual cleanup task to remove legacy .strm and .nfo files from StrmLibraryPath (/data/emby)
/// after switching to Virtual-First mode.
/// </summary>
public sealed class PruneEmbyStrmTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<PruneEmbyStrmTask> _logger;

    public PruneEmbyStrmTask(ILibraryManager libraryManager, ILogger<PruneEmbyStrmTask> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    public string Name => "Prune Legacy Federated .strm & .nfo Files";
    public string Key => "PruneEmbyStrmTask";
    public string Description => "Deletes legacy federated .strm/.nfo mirror files under StrmLibraryPath (/data/emby) after switching to Virtual Mode.";
    public string Category => "Media Federation";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(10);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var rootDir = !string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath.Trim() : "/data/emby";

        if (!Directory.Exists(rootDir))
        {
            progress.Report(100);
            return Task.CompletedTask;
        }

        var removed = 0;
        foreach (var sub in new[] { "movies", "tv" })
        {
            var dir = Path.Combine(rootDir, sub);
            if (!Directory.Exists(dir)) continue;

            foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".nfo", StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(file);
                    removed++;
                }
            }
        }

        _logger.LogInformation("Pruned {Count} legacy Emby .strm/.nfo files from {Root}", removed, rootDir);
        if (removed > 0)
        {
            _libraryManager.QueueLibraryScan();
        }

        progress.Report(100);
        return Task.CompletedTask;
    }
}
