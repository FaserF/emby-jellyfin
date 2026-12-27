using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.ScheduledTasks;

/// <summary>
/// Scheduled task that validates federated Emby/Jellyfin .strm URLs and prunes permanently dead (HTTP 404/410) entries.
/// </summary>
public sealed class ValidateEmbyStrmHealthTask : IScheduledTask
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly IDirectoryService? _directoryService;
    private readonly ILogger<ValidateEmbyStrmHealthTask> _logger;

    public ValidateEmbyStrmHealthTask(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        ILogger<ValidateEmbyStrmHealthTask> logger,
        IDirectoryService? directoryService = null)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _logger = logger;
        _directoryService = directoryService;
    }

    public string Name => "Validate & Prune Dead Federated .strm Links (404 Health Check)";
    public string Key => "ValidateEmbyStrmHealthTask";
    public string Description => "Probes federated .strm URLs and automatically removes permanently dead (HTTP 404/410) entries and empty directories.";
    public string Category => "Media Federation";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.WeeklyTrigger,
            DayOfWeek = DayOfWeek.Sunday,
            TimeOfDayTicks = TimeSpan.FromHours(5).Add(TimeSpan.FromMinutes(45)).Ticks
        }
    ];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        progress.Report(10);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var client = _httpClientFactory.CreateClient("Emby");
        var summary = await EmbyStreamHealthService.PruneDeadStrmsAsync(client, config, _logger, cancellationToken).ConfigureAwait(false);

        if (summary.RemovedDead > 0 || summary.RemovedEmptyDirs > 0)
        {
            var rootDir = !string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? config.StrmLibraryPath.Trim() : "/data/emby";
            var profilesDir = Path.Combine(rootDir, "profiles");
            var targets = Directory.Exists(profilesDir) ? new[] { profilesDir } : new[] { rootDir };
            await SyncEmbyLibraryTask.QueueTargetedRefreshAsync(_libraryManager, _directoryService, _logger, targets, cancellationToken).ConfigureAwait(false);
        }

        progress.Report(100);
    }
}
