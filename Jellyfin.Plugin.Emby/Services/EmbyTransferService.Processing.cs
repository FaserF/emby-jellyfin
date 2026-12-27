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


public sealed partial class EmbyTransferService
{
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

            using var resp = await client.OpenDownloadResponseAsync(profile, job.EmbyItemId, existingLength, ct, ifRange: job.ETag).ConfigureAwait(false);
            if (resp == null)
            {
                MarkFailed(job, "Remote Emby server returned an unsuccessful download response.");
                return;
            }

            var responseETag = resp.Headers.ETag?.ToString();
            if (!string.IsNullOrWhiteSpace(responseETag))
            {
                job.ETag = responseETag;
            }

            var isResume = resp.StatusCode == HttpStatusCode.PartialContent && existingLength > 0;
            if (existingLength > 0 && !isResume)
            {
                _logger.LogInformation("Remote file changed or server ignored Range for {Title}; restarting download from byte 0.", job.Title);
                existingLength = 0;
            }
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

            if (job.TotalBytes > 0 && File.Exists(job.TempPartPath))
            {
                var actualSize = new FileInfo(job.TempPartPath).Length;
                if (actualSize != job.TotalBytes)
                {
                    throw new IOException($"Incomplete download: expected {job.TotalBytes} bytes, got {actualSize} bytes.");
                }
            }

            File.Move(job.TempPartPath, job.TargetPath, overwrite: true);
            Interlocked.Add(ref _bytesTransferredAllTime, job.DownloadedBytes);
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

            if (_libraryManager != null)
            {
                using var coordinator = new FaserF.Jellyfin.Common.Library.DebouncedRefreshCoordinator(_libraryManager, logger: _logger);
                coordinator.ReportChangedPath(job.TargetPath);
                await coordinator.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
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
            if (job.RetryCount < MaxAutoRetries && job.Status != TransferStatus.Cancelled && !stoppingToken.IsCancellationRequested)
            {
                job.RetryCount++;
                var delaySec = Math.Min(60, (int)Math.Pow(2, job.RetryCount));
                job.Status = TransferStatus.Queued;
                job.ErrorMessage = $"Retry {job.RetryCount}/{MaxAutoRetries} in {delaySec}s: {ex.Message}";
                job.BytesPerSecond = 0;
                job.UpdatedUtc = DateTime.UtcNow;
                SaveState();
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(delaySec), stoppingToken).ConfigureAwait(false);
                        _queue.Writer.TryWrite(job.JobId);
                    }
                    catch (OperationCanceledException)
                    {
                        // Host shutting down
                    }
                }, stoppingToken);
            }
            else
            {
                MarkFailed(job, ex.Message);
            }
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
            List<EmbyTransferJob>? list = null;
            if (json.TrimStart().StartsWith('{'))
            {
                var env = JsonSerializer.Deserialize<TransferStateEnvelope>(json);
                if (env != null)
                {
                    _bytesTransferredAllTime = env.BytesTransferredAllTime;
                    list = env.Jobs;
                }
            }
            else
            {
                list = JsonSerializer.Deserialize<List<EmbyTransferJob>>(json);
            }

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

                var envelope = new TransferStateEnvelope
                {
                    BytesTransferredAllTime = Interlocked.Read(ref _bytesTransferredAllTime),
                    Jobs = _jobs.Values.ToList()
                };
                var json = JsonSerializer.Serialize(envelope);
                File.WriteAllText(_stateFilePath, json);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not save transfer state to {Path}", _stateFilePath);
            }
        }
    }
}
