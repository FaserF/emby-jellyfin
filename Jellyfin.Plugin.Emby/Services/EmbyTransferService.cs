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

public sealed class EmbyTransferService : BackgroundService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly EmbyMultiServerCoordinator _coordinator;
    private readonly ILibraryManager? _libraryManager;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<EmbyTransferService> _logger;
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, EmbyTransferJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _persistLock = new();
    private readonly string _stateFilePath;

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

    public async Task ProcessJobAsync(string jobId, CancellationToken stoppingToken)
    {
        if (!_jobs.TryGetValue(jobId, out var job) || job.Status == TransferStatus.Cancelled)
        {
            return;
        }

        var profile = _coordinator.ResolveProfile(job.ServerProfileId);
        if (profile == null)
        {
            MarkFailed(job, "Target Emby server profile not found.");
            return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _activeTokens[jobId] = linkedCts;
        var ct = linkedCts.Token;

        try
        {
            job.Status = TransferStatus.Downloading;
            job.UpdatedUtc = DateTime.UtcNow;
            SaveState();

            var dir = Path.GetDirectoryName(job.TargetPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var existingLength = File.Exists(job.TempPartPath) ? new FileInfo(job.TempPartPath).Length : 0L;
            using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());
            client.HttpClient.Timeout = TimeSpan.FromHours(6);

            using var resp = await client.OpenDownloadResponseAsync(profile, job.EmbyItemId, existingLength, ct).ConfigureAwait(false);
            if (resp == null)
            {
                MarkFailed(job, "Remote Emby server returned an unsuccessful download response.");
                return;
            }

            var isResume = resp.StatusCode == HttpStatusCode.PartialContent && existingLength > 0;
            var contentLength = resp.Content.Headers.ContentLength;
            if (isResume && contentLength.HasValue)
            {
                job.TotalBytes = existingLength + contentLength.Value;
                job.DownloadedBytes = existingLength;
            }
            else if (contentLength.HasValue)
            {
                job.TotalBytes = contentLength.Value;
                job.DownloadedBytes = 0;
            }

            var fileMode = isResume ? FileMode.Append : FileMode.Create;
            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(job.TempPartPath, fileMode, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                var windowStart = DateTime.UtcNow;
                long windowBytes = 0;
                var lastPersist = DateTime.UtcNow;

                int read;
                while ((read = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    job.DownloadedBytes += read;
                    windowBytes += read;

                    var elapsed = (DateTime.UtcNow - windowStart).TotalSeconds;
                    if (elapsed >= 1.0)
                    {
                        job.BytesPerSecond = windowBytes / elapsed;
                        windowStart = DateTime.UtcNow;
                        windowBytes = 0;
                    }

                    var limitKbps = (Plugin.Instance?.Configuration ?? new PluginConfiguration()).DownloadBandwidthLimitKbps;
                    if (limitKbps > 0 && job.BytesPerSecond > limitKbps * 1024.0)
                    {
                        await Task.Delay(50, ct).ConfigureAwait(false);
                    }

                    if ((DateTime.UtcNow - lastPersist).TotalSeconds >= 5)
                    {
                        job.UpdatedUtc = DateTime.UtcNow;
                        SaveState();
                        lastPersist = DateTime.UtcNow;
                    }
                }
            }

            File.Move(job.TempPartPath, job.TargetPath, overwrite: true);
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            if (config.AutoRemoveStrmOnDownload &&
                !string.IsNullOrWhiteSpace(job.StrmPathToRemove) &&
                File.Exists(job.StrmPathToRemove) &&
                !string.Equals(job.StrmPathToRemove, job.TargetPath, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(job.StrmPathToRemove);
            }

            job.Status = TransferStatus.Completed;
            job.BytesPerSecond = 0;
            job.UpdatedUtc = DateTime.UtcNow;
            SaveState();

            _libraryManager?.QueueLibraryScan();
        }
        catch (OperationCanceledException)
        {
            job.Status = job.Status == TransferStatus.Cancelled ? TransferStatus.Cancelled : TransferStatus.Paused;
            job.BytesPerSecond = 0;
            job.UpdatedUtc = DateTime.UtcNow;
            SaveState();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Transfer failed for {Title} ({JobId})", job.Title, job.JobId);
            MarkFailed(job, ex.Message);
        }
        finally
        {
            _activeTokens.TryRemove(jobId, out _);
        }
    }

    private void MarkFailed(EmbyTransferJob job, string error)
    {
        job.Status = TransferStatus.Failed;
        job.ErrorMessage = error;
        job.BytesPerSecond = 0;
        job.UpdatedUtc = DateTime.UtcNow;
        SaveState();
    }

    private static string ResolveExtension(EmbyItemDto item)
    {
        var container = item.MediaSources?.FirstOrDefault()?.Container;
        if (string.IsNullOrWhiteSpace(container))
        {
            return ".mkv";
        }

        var first = container.Split(',')[0].Trim().TrimStart('.');
        return string.IsNullOrWhiteSpace(first) ? ".mkv" : $".{first}";
    }

    private static string BuildDefaultTargetPath(string root, EmbyItemDto item, string ext)
    {
        var safeName = string.Concat(item.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        if (string.Equals(item.Type, "Episode", StringComparison.OrdinalIgnoreCase))
        {
            var series = string.Concat((item.SeriesName ?? "Unknown Series").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
            var season = $"Season {(item.ParentIndexNumber ?? 1):D2}";
            var epNum = $"S{(item.ParentIndexNumber ?? 1):D2}E{(item.IndexNumber ?? 1):D2}";
            return Path.Combine(root, "tv", series, season, $"{epNum} - {safeName}{ext}");
        }

        var yearPart = item.ProductionYear.HasValue ? $" ({item.ProductionYear.Value})" : string.Empty;
        var folder = $"{safeName}{yearPart}";
        return Path.Combine(root, "movies", folder, $"{folder}{ext}");
    }

    private void LoadState()
    {
        try
        {
            if (!File.Exists(_stateFilePath)) return;
            var json = File.ReadAllText(_stateFilePath);
            var list = JsonSerializer.Deserialize<List<EmbyTransferJob>>(json);
            if (list == null) return;
            foreach (var job in list)
            {
                _jobs[job.JobId] = job;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load transfer state from {Path}", _stateFilePath);
        }
    }

    private void SaveState()
    {
        lock (_persistLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_stateFilePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var json = JsonSerializer.Serialize(_jobs.Values.ToList());
                File.WriteAllText(_stateFilePath, json);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not save transfer state to {Path}", _stateFilePath);
            }
        }
    }
}
