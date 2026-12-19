namespace Jellyfin.Plugin.Emby.Models;

public enum TransferStatus
{
    Queued = 0,
    Downloading = 1,
    Paused = 2,
    Completed = 3,
    Failed = 4,
    Cancelled = 5
}

public class EmbyTransferJob
{
    public string JobId { get; set; } = Guid.NewGuid().ToString("N");
    public string ServerProfileId { get; set; } = string.Empty;
    public string ServerName { get; set; } = string.Empty;
    public string EmbyItemId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string MediaType { get; set; } = "Movie";
    public string TargetPath { get; set; } = string.Empty;
    public string TempPartPath { get; set; } = string.Empty;
    public string? StrmPathToRemove { get; set; }
    public long TotalBytes { get; set; }
    public long DownloadedBytes { get; set; }
    public double BytesPerSecond { get; set; }
    public string? ETag { get; set; }
    public int RetryCount { get; set; }
    public TransferStatus Status { get; set; } = TransferStatus.Queued;
    public string? ErrorMessage { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public class TransferStateEnvelope
{
    public long BytesTransferredAllTime { get; set; }
    public List<EmbyTransferJob> Jobs { get; set; } = new();
}

public sealed record EmbyTransferStats(
    int ActiveCount,
    int QueuedCount,
    int CompletedCount,
    int FailedCount,
    long TotalBytesDone,
    long TotalBytesQueued,
    double AvgBytesPerSecond,
    double? EtaSeconds,
    long BytesTransferredAllTime);

public class EnqueueTransferRequest
{
    public string? ServerProfileId { get; set; }
    public string EmbyItemId { get; set; } = string.Empty;
    public string? TargetPath { get; set; }
    public string? StrmPathToRemove { get; set; }
}

public class EnqueueCollectionRequest
{
    public string? ServerProfileId { get; set; }
    public string CollectionId { get; set; } = string.Empty;
    public string? CollectionType { get; set; }
    public bool SkipOwned { get; set; } = true;
}

public class BatchAvailabilityItem
{
    public string Key { get; set; } = string.Empty;
    public string MediaType { get; set; } = "movie";
    public string? TmdbId { get; set; }
    public string? TvdbId { get; set; }
    public string? ImdbId { get; set; }
}

public class BatchAvailabilityRequest
{
    public List<BatchAvailabilityItem> Items { get; set; } = new();
}
