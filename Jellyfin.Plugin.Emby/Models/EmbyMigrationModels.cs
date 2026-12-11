namespace Jellyfin.Plugin.Emby.Models;

public class EmbyMigrationDryRunRequest
{
    public string SourceRoot { get; set; } = "/data/cloud_pool";
    public bool IncludeMovies { get; set; } = true;
    public bool IncludeSeries { get; set; } = true;
}

public class EmbyMigrationExecuteRequest
{
    public string PlanId { get; set; } = string.Empty;
    public bool ConfirmDelete { get; set; }
    public List<string> OverrideKeys { get; set; } = new();
}

public class EmbyMigrationItem
{
    public string Key { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string MediaType { get; set; } = "Movie";
    public string SourcePath { get; set; } = string.Empty;
    public long SourceSizeBytes { get; set; }
    public string ServerProfileId { get; set; } = string.Empty;
    public string EmbyItemId { get; set; } = string.Empty;
    public string TargetStrmPath { get; set; } = string.Empty;
    public bool WarnBetterQuality { get; set; }
    public string QualityNote { get; set; } = string.Empty;
    public string Status { get; set; } = "Planned";
}

public class EmbyMigrationReport
{
    public string PlanId { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public bool DryRun { get; set; } = true;
    public string SourceRoot { get; set; } = string.Empty;
    public string TargetRoot { get; set; } = string.Empty;
    public List<EmbyMigrationItem> Items { get; set; } = new();
    public List<string> Errors { get; set; } = new();
}
