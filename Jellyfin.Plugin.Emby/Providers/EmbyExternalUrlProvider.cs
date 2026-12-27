using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;

namespace Jellyfin.Plugin.Emby.Providers;

/// <summary>
/// Registers official clickable web links to the federated peer Emby server in the Jellyfin UI.
/// Appears natively under the item's 'Links' footer section.
/// </summary>
public class EmbyExternalUrlProvider : IExternalUrlProvider
{
    public string Name => "Emby Web";

    public IEnumerable<string> GetExternalUrls(BaseItem item)
    {
        if (item is not Movie && item is not Series && item is not Season && item is not Episode)
        {
            return Enumerable.Empty<string>();
        }

        var embyId = EmbyIdKeys.GetItemId(item.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(item.Path);
        if (string.IsNullOrWhiteSpace(embyId))
        {
            return Enumerable.Empty<string>();
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var profiles = config.GetEffectiveServerProfiles(includeDisabled: true);
        var normalizedPath = item.Path?.Replace('\\', '/') ?? string.Empty;
        var profile = profiles.FirstOrDefault(p =>
            p.LibraryMode != ProfileLibraryMode.Shared &&
            normalizedPath.Contains($"/profiles/{p.GetProfileSlug()}/", StringComparison.OrdinalIgnoreCase))
            ?? (normalizedPath.Contains("/profiles/", StringComparison.OrdinalIgnoreCase)
                ? null
                : profiles.FirstOrDefault());

        if (profile == null && normalizedPath.Contains("/profiles/", StringComparison.OrdinalIgnoreCase))
        {
            return Enumerable.Empty<string>();
        }

        if (profile != null)
        {
            var overrideBase = string.Equals(profile.Id, "default", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(config.PublicServerUrl)
                ? config.PublicServerUrl
                : null;
            var profileUrl = profile.GetWebItemUrl(embyId, null, overrideBase);
            if (!string.IsNullOrWhiteSpace(profileUrl))
            {
                return new[] { profileUrl };
            }
        }

        var baseUrl = !string.IsNullOrWhiteSpace(config.PublicServerUrl)
            ? config.PublicServerUrl
            : config.EmbyServerUrl;

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return Enumerable.Empty<string>();
        }

        var srvId = !string.IsNullOrWhiteSpace(config.EmbyServerId)
            ? config.EmbyServerId
            : "4cc53aaa34c54807874062c289fd8d47";

        var fallbackProfile = new EmbyServerProfile
        {
            ServerUrl = baseUrl,
            ServerId = srvId,
            ServerType = config.EmbyServerType,
            DetectedServerType = config.EmbyDetectedServerType
        };
        return new[] { fallbackProfile.GetWebItemUrl(embyId) };
    }
}
