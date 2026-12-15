using Jellyfin.Plugin.Emby.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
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
    private readonly IDirectoryService? _directoryService;
    private readonly ILogger<PruneEmbyStrmTask> _logger;

    public PruneEmbyStrmTask(ILibraryManager libraryManager, ILogger<PruneEmbyStrmTask> logger, IDirectoryService? directoryService = null)
    {
        _libraryManager = libraryManager;
        _logger = logger;
        _directoryService = directoryService;
    }

    public string Name => "Prune Legacy Federated .strm & .nfo Files";
    public string Key => "PruneEmbyStrmTask";
    public string Description => "Deletes legacy federated .strm/.nfo mirror files under StrmLibraryPath (/data/emby) after switching to Virtual Mode.";
    public string Category => "Media Federation";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(10);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var rootDir = !string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath.Trim() : "/data/emby";

        if (!Directory.Exists(rootDir))
        {
            progress.Report(100);
            return;
        }

        var removed = 0;
        var changedDirs = new List<string>();
        foreach (var sub in new[] { "movies", "tv" })
        {
            var dir = Path.Combine(rootDir, sub);
            if (!Directory.Exists(dir)) continue;
            var dirRemoved = 0;

            foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".nfo", StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(file);
                    removed++;
                    dirRemoved++;
                }
            }

            if (dirRemoved > 0)
            {
                changedDirs.Add(dir);
            }
        }

        _logger.LogInformation("Pruned {Count} legacy Emby .strm/.nfo files from {Root}", removed, rootDir);
        if (removed > 0)
        {
            await SyncEmbyLibraryTask.QueueTargetedRefreshAsync(_libraryManager, _directoryService, _logger, changedDirs, cancellationToken).ConfigureAwait(false);
        }

        progress.Report(100);
    }
}
