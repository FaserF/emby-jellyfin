using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Services;

public sealed partial class EmbyTransferService : BackgroundService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly EmbyMultiServerCoordinator _coordinator;
    private readonly ILibraryManager? _libraryManager;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<EmbyTransferService> _logger;
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, EmbyTransferJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeTokens = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxAutoRetries = 5;
    private readonly object _persistLock = new();
    private readonly string _stateFilePath;
    private long _bytesTransferredAllTime;

    public EmbyTransferService(
        IHttpClientFactory httpClientFactory,
        EmbyMultiServerCoordinator coordinator,
        ILoggerFactory loggerFactory,
        ILogger<EmbyTransferService> logger,
        ILibraryManager? libraryManager = null,
        string? stateFilePath = null)
    {
        _httpClientFactory = httpClientFactory;
        _coordinator = coordinator;
        _loggerFactory = loggerFactory;
        _logger = logger;
        _libraryManager = libraryManager;
        var dataDir = Plugin.Instance?.DataFolderPath ?? Path.GetTempPath();
        _stateFilePath = stateFilePath ?? Path.Combine(dataDir, "emby-transfers.json");
        LoadState();
    }

    public IReadOnlyList<EmbyTransferJob> GetJobs()
        => _jobs.Values.OrderByDescending(j => j.CreatedUtc).ToList();

    public EmbyTransferStats GetStats()
    {
        var all = _jobs.Values.ToList();
        var active = all.Where(j => j.Status == TransferStatus.Downloading).ToList();
        var queued = all.Where(j => j.Status == TransferStatus.Queued).ToList();
        var completedCount = all.Count(j => j.Status == TransferStatus.Completed);
        var failedCount = all.Count(j => j.Status == TransferStatus.Failed);
        var totalDone = active.Sum(j => j.DownloadedBytes) + all.Where(j => j.Status == TransferStatus.Completed).Sum(j => j.DownloadedBytes);
        var totalQueued = active.Sum(j => Math.Max(0, j.TotalBytes - j.DownloadedBytes)) + queued.Sum(j => Math.Max(0, j.TotalBytes - j.DownloadedBytes));
        var avgSpeed = active.Sum(j => j.BytesPerSecond);
        double? eta = avgSpeed > 1.0 && totalQueued > 0 ? totalQueued / avgSpeed : null;
        return new EmbyTransferStats(
            ActiveCount: active.Count,
            QueuedCount: queued.Count,
            CompletedCount: completedCount,
            FailedCount: failedCount,
            TotalBytesDone: totalDone,
            TotalBytesQueued: totalQueued,
            AvgBytesPerSecond: avgSpeed,
            EtaSeconds: eta,
            BytesTransferredAllTime: Interlocked.Read(ref _bytesTransferredAllTime));
    }

    public async Task<(int EnqueuedCount, int SkippedOwnedCount, List<EmbyTransferJob> Jobs)> EnqueueCollectionAsync(
        EnqueueCollectionRequest request,
        CancellationToken cancellationToken = default)
    {
        var profile = _coordinator.ResolveProfile(request.ServerProfileId);
        if (profile == null || string.IsNullOrWhiteSpace(request.CollectionId))
        {
            return (0, 0, new List<EmbyTransferJob>());
        }

        using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());
        var items = await client.GetCollectionItemsAsync(profile, request.CollectionId, cancellationToken).ConfigureAwait(false);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var root = string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? "/data/emby" : config.StrmLibraryPath.TrimEnd('/', '\\');
        var enqueued = new List<EmbyTransferJob>();
        var skipped = 0;

        foreach (var item in items)
        {
            if (string.Equals(item.Type, "Series", StringComparison.OrdinalIgnoreCase))
            {
                var eps = await client.GetItemsForProfileAsync(profile, "Episode", parentId: item.Id, limit: 500, cancellationToken: cancellationToken).ConfigureAwait(false);
                foreach (var ep in eps)
                {
                    var extEp = ResolveExtension(ep);
                    var targetEp = BuildDefaultTargetPath(root, ep, extEp);
                    if (request.SkipOwned && File.Exists(targetEp))
                    {
                        skipped++;
                        continue;
                    }

                    enqueued.Add(EnqueueJob(new EmbyTransferJob
                    {
                        ServerProfileId = profile.Id,
                        ServerName = profile.Name,
                        EmbyItemId = ep.Id,
                        Title = ep.Name,
                        MediaType = ep.Type,
                        TargetPath = targetEp,
                        TempPartPath = $"{targetEp}.part",
                        StrmPathToRemove = Path.ChangeExtension(targetEp, ".strm")
                    }));
                }

                continue;
            }

            var ext = ResolveExtension(item);
            var targetPath = BuildDefaultTargetPath(root, item, ext);
            if (request.SkipOwned && File.Exists(targetPath))
            {
                skipped++;
                continue;
            }

            enqueued.Add(EnqueueJob(new EmbyTransferJob
            {
                ServerProfileId = profile.Id,
                ServerName = profile.Name,
                EmbyItemId = item.Id,
                Title = item.Name,
                MediaType = item.Type,
                TargetPath = targetPath,
                TempPartPath = $"{targetPath}.part",
                StrmPathToRemove = Path.ChangeExtension(targetPath, ".strm")
            }));
        }

        return (enqueued.Count, skipped, enqueued);
    }

    public EmbyTransferJob EnqueueJob(EmbyTransferJob job)
    {
        if (string.IsNullOrWhiteSpace(job.JobId))
        {
            job.JobId = Guid.NewGuid().ToString("N");
        }

        if (string.IsNullOrWhiteSpace(job.TempPartPath))
        {
            job.TempPartPath = $"{job.TargetPath}.part";
        }

        // Deduplicate active/queued transfers for the same target path
        var existing = _jobs.Values.FirstOrDefault(j =>
            string.Equals(j.TargetPath, job.TargetPath, StringComparison.OrdinalIgnoreCase) &&
            (j.Status == TransferStatus.Queued || j.Status == TransferStatus.Downloading));
        if (existing != null)
        {
            return existing;
        }

        job.Status = TransferStatus.Queued;
        job.UpdatedUtc = DateTime.UtcNow;
        _jobs[job.JobId] = job;
        SaveState();
        _queue.Writer.TryWrite(job.JobId);
        return job;
    }

    public async Task<EmbyTransferJob?> EnqueueByEmbyItemAsync(
        EnqueueTransferRequest request,
        CancellationToken cancellationToken = default)
    {
        var profile = _coordinator.ResolveProfile(request.ServerProfileId);
        if (profile == null || string.IsNullOrWhiteSpace(request.EmbyItemId))
        {
            return null;
        }

        using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());
        var item = await client.GetItemForProfileAsync(profile, request.EmbyItemId, cancellationToken).ConfigureAwait(false);
        if (item == null)
        {
            return null;
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var root = string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? "/data/emby" : config.StrmLibraryPath.TrimEnd('/', '\\');
        var ext = ResolveExtension(item);
        var targetPath = !string.IsNullOrWhiteSpace(request.TargetPath)
            ? request.TargetPath
            : BuildDefaultTargetPath(root, item, ext);

        var strmPath = !string.IsNullOrWhiteSpace(request.StrmPathToRemove)
            ? request.StrmPathToRemove
            : Path.ChangeExtension(targetPath, ".strm");

        return EnqueueJob(new EmbyTransferJob
        {
            ServerProfileId = profile.Id,
            ServerName = profile.Name,
            EmbyItemId = item.Id,
            Title = item.Name,
            MediaType = item.Type,
            TargetPath = targetPath,
            TempPartPath = $"{targetPath}.part",
            StrmPathToRemove = strmPath
        });
    }

    public bool EnqueueSyncItem(EmbyServerProfile profile, EmbyItemDto item, string targetStemPath, string strmPath)
    {
        var ext = ResolveExtension(item);
        var targetPath = $"{targetStemPath}{ext}";
        if (File.Exists(targetPath))
        {
            return false;
        }

        EnqueueJob(new EmbyTransferJob
        {
            ServerProfileId = profile.Id,
            ServerName = profile.Name,
            EmbyItemId = item.Id,
            Title = item.Name,
            MediaType = item.Type,
            TargetPath = targetPath,
            TempPartPath = $"{targetPath}.part",
            StrmPathToRemove = strmPath
        });
        return true;
    }

    public bool CancelJob(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var job))
        {
            return false;
        }

        if (_activeTokens.TryGetValue(jobId, out var cts))
        {
            cts.Cancel();
        }

        job.Status = TransferStatus.Cancelled;
        job.BytesPerSecond = 0;
        job.UpdatedUtc = DateTime.UtcNow;
        SaveState();
        return true;
    }

    public bool RetryJob(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var job))
        {
            return false;
        }

        if (job.Status != TransferStatus.Failed && job.Status != TransferStatus.Cancelled && job.Status != TransferStatus.Paused)
        {
            return false;
        }

        job.Status = TransferStatus.Queued;
        job.ErrorMessage = null;
        job.UpdatedUtc = DateTime.UtcNow;
        SaveState();
        _queue.Writer.TryWrite(job.JobId);
        return true;
    }

    public int ClearCompleted()
    {
        var toRemove = _jobs.Values
            .Where(j => j.Status == TransferStatus.Completed || j.Status == TransferStatus.Cancelled)
            .Select(j => j.JobId)
            .ToList();
        foreach (var id in toRemove)
        {
            _jobs.TryRemove(id, out _);
        }

        SaveState();
        return toRemove.Count;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var pending in _jobs.Values.Where(j => j.Status == TransferStatus.Queued || j.Status == TransferStatus.Downloading))
        {
            pending.Status = TransferStatus.Queued;
            _queue.Writer.TryWrite(pending.JobId);
        }

        var running = new List<Task>();
        await foreach (var jobId in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var maxConcurrent = Math.Clamp(config.MaxConcurrentDownloads, 1, 8);
            running.RemoveAll(t => t.IsCompleted);
            while (running.Count >= maxConcurrent)
            {
                await Task.WhenAny(running).ConfigureAwait(false);
                running.RemoveAll(t => t.IsCompleted);
            }

            running.Add(Task.Run(() => ProcessJobAsync(jobId, stoppingToken), stoppingToken));
        }

        await Task.WhenAll(running).ConfigureAwait(false);
    }

}
