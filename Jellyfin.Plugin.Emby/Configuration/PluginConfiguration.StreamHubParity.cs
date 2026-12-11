namespace Jellyfin.Plugin.Emby.Configuration;

public partial class PluginConfiguration
{
    public bool EnableArrIndexer { get; set; }
    public string ArrApiKey { get; set; } = string.Empty;

    public bool EnableMediaSegments { get; set; } = true;
    public bool EnableTimelineChapters { get; set; } = true;

    public bool EnableSymlink { get; set; }
    public string DedicatedStoragePath { get; set; } = string.Empty;
}
