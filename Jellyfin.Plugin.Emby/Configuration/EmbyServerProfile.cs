namespace Jellyfin.Plugin.Emby.Configuration;

public enum EmbySyncMode
{
    Strm = 0,
    FullDownload = 1
}

public class EmbyServerProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Primary Emby";
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; } = 10;

    public string ServerUrl { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string ServerId { get; set; } = string.Empty;

    public EmbySyncMode? SyncMode { get; set; }
    public bool EnableLibraryFederation { get; set; } = true;
    public bool EnablePlayheadSync { get; set; }
    public bool EnableFavoriteSync { get; set; }
    public int ApiRequestDelayMs { get; set; } = 50;
    public DateTime? LastSyncUtc { get; set; }
    public int LastSyncItemCount { get; set; }

    public List<EmbyUserAccountEntry> UserAccounts { get; set; } = new();

    public string GetNormalizedUrl()
        => string.IsNullOrWhiteSpace(ServerUrl) ? string.Empty : ServerUrl.Trim().TrimEnd('/');

    public EmbyUserAccountEntry? GetAccountForUser(string? usernameOrId, bool allowPublicFallback)
    {
        var normalized = PluginConfiguration.NormalizeId(usernameOrId);
        if (!string.IsNullOrWhiteSpace(normalized) && UserAccounts != null)
        {
            var match = UserAccounts.FirstOrDefault(u =>
                string.Equals(PluginConfiguration.NormalizeId(u.JellyfinUser), normalized, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(PluginConfiguration.NormalizeId(u.JellyfinUserId), normalized, StringComparison.OrdinalIgnoreCase));
            if (match != null && (!string.IsNullOrWhiteSpace(match.AccessToken) || !string.IsNullOrWhiteSpace(match.EmbyPassword)))
            {
                return match;
            }
        }

        if (allowPublicFallback && (!string.IsNullOrWhiteSpace(ApiKey) || !string.IsNullOrWhiteSpace(Password)))
        {
            return new EmbyUserAccountEntry
            {
                EmbyServerUrl = ServerUrl,
                EmbyUsername = Username,
                EmbyPassword = Password,
                EmbyUserId = UserId,
                AccessToken = ApiKey,
                ServerId = ServerId
            };
        }

        return null;
    }
}
