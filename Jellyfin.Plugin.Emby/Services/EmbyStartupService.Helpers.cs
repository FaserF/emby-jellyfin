using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Providers;
using Jellyfin.Plugin.Emby.ScheduledTasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Services;


public partial class EmbyStartupService
{
    private static bool ContainsNormalizedPath(IEnumerable<string>? locations, string candidate)
    {
        if (locations == null || string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var normCandidate = candidate.Replace('\\', '/').TrimEnd('/');
        return locations.Any(l => !string.IsNullOrWhiteSpace(l) &&
                                  string.Equals(l.Replace('\\', '/').TrimEnd('/'), normCandidate, StringComparison.OrdinalIgnoreCase));
    }

    private async Task EnsureDedicatedLibraryPairAsync(
        IReadOnlyList<VirtualFolderInfo> vfs,
        string moviesLibName,
        string moviesDir,
        string seriesLibName,
        string tvDir,
        PluginConfiguration config)
    {
        var existingMovies = vfs.FirstOrDefault(v => string.Equals(v.Name, moviesLibName, StringComparison.OrdinalIgnoreCase));
        if (config.EnableMoviesFederation)
        {
            if (existingMovies == null)
            {
                var movieOpts = BuildFastEmbyLibraryOptions(moviesDir, "Movie");
                await _libraryManager.AddVirtualFolder(moviesLibName, CollectionTypeOptions.movies, movieOpts, true).ConfigureAwait(false);
                _logger.LogInformation("Created dedicated Jellyfin library '{Library}' pointing to {Path}", moviesLibName, moviesDir);
            }
            else if (!ContainsNormalizedPath(existingMovies.Locations, moviesDir))
            {
                _libraryManager.AddMediaPath(existingMovies.Name, new MediaPathInfo { Path = moviesDir });
                _logger.LogInformation("Repaired dedicated Jellyfin library '{Library}' by attaching {Path}", existingMovies.Name, moviesDir);
            }
        }

        var existingSeries = vfs.FirstOrDefault(v => string.Equals(v.Name, seriesLibName, StringComparison.OrdinalIgnoreCase));
        if (config.EnableSeriesFederation)
        {
            if (existingSeries == null)
            {
                var seriesOpts = BuildFastEmbyLibraryOptions(tvDir, "Series");
                await _libraryManager.AddVirtualFolder(seriesLibName, CollectionTypeOptions.tvshows, seriesOpts, true).ConfigureAwait(false);
                _logger.LogInformation("Created dedicated Jellyfin library '{Library}' pointing to {Path}", seriesLibName, tvDir);
            }
            else if (!ContainsNormalizedPath(existingSeries.Locations, tvDir))
            {
                _libraryManager.AddMediaPath(existingSeries.Name, new MediaPathInfo { Path = tvDir });
                _logger.LogInformation("Repaired dedicated Jellyfin library '{Library}' by attaching {Path}", existingSeries.Name, tvDir);
            }
        }
    }

    private void AttachPathsToMainLibraries(
        IReadOnlyList<VirtualFolderInfo> vfs,
        string moviesDir,
        string tvDir,
        PluginConfiguration config)
    {
        var moviesVf = vfs.FirstOrDefault(v => string.Equals(v.Name, "Filme", StringComparison.OrdinalIgnoreCase))
                       ?? vfs.FirstOrDefault(v => string.Equals(v.Name, "Movies", StringComparison.OrdinalIgnoreCase))
                       ?? vfs.FirstOrDefault(v => v.CollectionType == CollectionTypeOptions.movies || string.Equals(v.CollectionType?.ToString(), "movies", StringComparison.OrdinalIgnoreCase));
        if (moviesVf != null && config.EnableMoviesFederation && !ContainsNormalizedPath(moviesVf.Locations, moviesDir))
        {
            _libraryManager.AddMediaPath(moviesVf.Name, new MediaPathInfo { Path = moviesDir });
            _logger.LogInformation("Merged profile movies path {Path} into main library '{Library}'", moviesDir, moviesVf.Name);
        }

        var seriesVf = vfs.FirstOrDefault(v => string.Equals(v.Name, "Serien", StringComparison.OrdinalIgnoreCase))
                       ?? vfs.FirstOrDefault(v => string.Equals(v.Name, "Shows", StringComparison.OrdinalIgnoreCase))
                       ?? vfs.FirstOrDefault(v => string.Equals(v.Name, "TV", StringComparison.OrdinalIgnoreCase))
                       ?? vfs.FirstOrDefault(v => v.CollectionType == CollectionTypeOptions.tvshows || string.Equals(v.CollectionType?.ToString(), "tvshows", StringComparison.OrdinalIgnoreCase));
        if (seriesVf != null && config.EnableSeriesFederation && !ContainsNormalizedPath(seriesVf.Locations, tvDir))
        {
            _libraryManager.AddMediaPath(seriesVf.Name, new MediaPathInfo { Path = tvDir });
            _logger.LogInformation("Merged profile series path {Path} into main library '{Library}'", tvDir, seriesVf.Name);
        }
    }

    private static EmbyServerProfile? ResolveProfileFromPath(PluginConfiguration config, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = path.Replace('\\', '/');
        return config.GetEffectiveServerProfiles(includeDisabled: true)
            .FirstOrDefault(p => p.LibraryMode != ProfileLibraryMode.Shared &&
                                 normalized.Contains($"/profiles/{p.GetProfileSlug()}/", StringComparison.OrdinalIgnoreCase));
    }

    private async void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            if (!config.EnablePlayheadSync || e.Item == null)
            {
                return;
            }

            var embyId = EmbyIdKeys.GetItemId(e.Item.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(e.Item.Path);
            if (string.IsNullOrWhiteSpace(embyId))
            {
                return;
            }

            var profile = ResolveProfileFromPath(config, e.Item.Path);
            using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());

            if (profile != null && profile.GetEffectiveServerType() == RemoteServerType.Silo)
            {
                if (e.PlayedToCompletion)
                {
                    await client.SetPlayedStatusForProfileAsync(profile, embyId, true, CancellationToken.None).ConfigureAwait(false);
                }
                else if (e.PlaybackPositionTicks.HasValue && e.PlaybackPositionTicks.Value > 0)
                {
                    await client.SyncProgressForProfileAsync(profile, embyId, e.PlaybackPositionTicks.Value, e.Item.RunTimeTicks, CancellationToken.None).ConfigureAwait(false);
                }

                return;
            }

            if (!e.PlayedToCompletion)
            {
                return;
            }

            var userKey = e.Users?.FirstOrDefault()?.Id.ToString("N");
            if (profile != null)
            {
                await client.SetPlayedStatusForProfileAsync(profile, embyId, true, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await client.SetPlayedStatusAsync(embyId, true, userKey, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error syncing playback completion to Emby");
        }
    }

    private async void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        try
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            if (!config.EnableFavoriteSync || e.Item == null || e.UserData == null)
            {
                return;
            }

            if (e.SaveReason != UserDataSaveReason.UpdateUserRating && e.SaveReason != UserDataSaveReason.TogglePlayed)
            {
                return;
            }

            var embyId = EmbyIdKeys.GetItemId(e.Item.ProviderIds) ?? EmbyIdKeys.ExtractItemIdFromPath(e.Item.Path);
            if (string.IsNullOrWhiteSpace(embyId))
            {
                return;
            }

            var userKey = e.UserId.Equals(Guid.Empty) ? null : e.UserId.ToString("N");
            var profile = ResolveProfileFromPath(config, e.Item.Path);
            using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());

            if (e.SaveReason == UserDataSaveReason.UpdateUserRating)
            {
                if (profile != null)
                {
                    await client.SetFavoriteStatusForProfileAsync(profile, embyId, e.UserData.IsFavorite, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await client.SetFavoriteStatusAsync(embyId, e.UserData.IsFavorite, userKey, CancellationToken.None).ConfigureAwait(false);
                }
            }
            else if (e.SaveReason == UserDataSaveReason.TogglePlayed && config.EnablePlayheadSync)
            {
                if (profile != null)
                {
                    await client.SetPlayedStatusForProfileAsync(profile, embyId, e.UserData.Played, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await client.SetPlayedStatusAsync(embyId, e.UserData.Played, userKey, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error syncing user data to Emby");
        }
    }

    internal static LibraryOptions BuildFastEmbyLibraryOptions(string path, string type)
    {
        return new LibraryOptions
        {
            Enabled = true,
            EnablePhotos = false,
#pragma warning disable CS0618
            EnableInternetProviders = true,
#pragma warning restore CS0618
            EnableRealtimeMonitor = false,
            EnableLUFSScan = false,
            EnableChapterImageExtraction = false,
            ExtractChapterImagesDuringLibraryScan = false,
            EnableTrickplayImageExtraction = false,
            ExtractTrickplayImagesDuringLibraryScan = false,
            SaveLocalMetadata = false,
            AutomaticallyAddToCollection = false,
            PathInfos = new[] { new MediaPathInfo { Path = path } },
            TypeOptions = new[]
            {
                new TypeOptions
                {
                    Type = type,
                    MetadataFetchers = new[] { "Emby", "Nfo", "TheMovieDb", "The Open Movie Database" },
                    MetadataFetcherOrder = new[] { "Emby", "Nfo", "TheMovieDb", "The Open Movie Database" },
                    ImageFetchers = new[] { "Emby", "TheMovieDb", "The Open Movie Database" },
                    ImageFetcherOrder = new[] { "Emby", "TheMovieDb", "The Open Movie Database" },
                    ImageOptions = new[]
                    {
                        new ImageOption { Type = ImageType.Primary, Limit = 1, MinWidth = 0 },
                        new ImageOption { Type = ImageType.Backdrop, Limit = 1, MinWidth = 0 },
                        new ImageOption { Type = ImageType.Logo, Limit = 1, MinWidth = 0 }
                    }
                }
            }
        };
    }

    private static bool IsMainSharedLibraryName(string? libName)
    {
        if (string.IsNullOrWhiteSpace(libName))
        {
            return false;
        }

        var trimmed = libName.Trim();
        return trimmed.Equals("Filme", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("Serien", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("Movies", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("TV Shows", StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<int> EnsureAllUsersHaveEmbyLibraryAccessAsync(
        ILibraryManager? libraryManager,
        IUserManager? userManager,
        IEnumerable<string> libraryNames,
        ILogger? logger = null)
    {
        if (libraryManager == null || userManager == null)
        {
            return 0;
        }

        var wantedNames = new HashSet<string>(
            libraryNames.Where(n => !string.IsNullOrWhiteSpace(n) && !IsMainSharedLibraryName(n)).Select(n => n.Trim()),
            StringComparer.OrdinalIgnoreCase);
        if (wantedNames.Count == 0)
        {
            return 0;
        }

        var embyFolderIds = libraryManager.GetVirtualFolders()
            .Where(v => wantedNames.Contains(v.Name) && !string.IsNullOrWhiteSpace(v.ItemId))
            .Select(v => Guid.TryParse(v.ItemId, out var g) ? g.ToString("N") : v.ItemId.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (embyFolderIds.Count == 0)
        {
            return 0;
        }

        var updatedUsers = 0;
        foreach (var user in userManager.GetUsers().ToList())
        {
            if (user.HasPermission(PermissionKind.EnableAllFolders))
            {
                continue;
            }

            var current = (user.GetPreference(PreferenceKind.EnabledFolders) ?? Array.Empty<string>()).ToList();
            var existing = new HashSet<string>(
                current.Select(x => Guid.TryParse(x, out var g) ? g.ToString("N") : x.Trim()),
                StringComparer.OrdinalIgnoreCase);
            var added = 0;
            foreach (var fid in embyFolderIds)
            {
                if (existing.Add(fid))
                {
                    current.Add(fid);
                    added++;
                }
            }

            if (added > 0)
            {
                user.SetPreference(PreferenceKind.EnabledFolders, current.ToArray());
                await userManager.UpdateUserAsync(user).ConfigureAwait(false);
                updatedUsers++;
                logger?.LogInformation(
                    "Granted user '{Username}' access to {Count} Emby federation library/libraries.",
                    user.Username, added);
            }
        }

        return updatedUsers;
    }

    private void EnsureLibraryArtwork(string mediaDir, string libName, string type)
    {
        try
        {
            var asmDir = Path.GetDirectoryName(typeof(EmbyStartupService).Assembly.Location) ?? string.Empty;
            var artworkSubdir = Path.Combine(asmDir, "Artwork");

            // Clean up any unwanted logo/backdrop/banner/thumb/poster images from mediaDir that cause movies/shows to inherit library logos or thumbs
            foreach (var unwanted in new[] { "logo.png", "backdrop.png", "banner.png", "thumb.png", "poster.png", "logo.jpg", "backdrop.jpg", "banner.jpg", "thumb.jpg", "poster.jpg" })
            {
                var p = Path.Combine(mediaDir, unwanted);
                if (File.Exists(p))
                {
                    try
                    {
                        File.Delete(p);
                    }
                    catch
                    {
                        // Ignore cleanup errors
                    }
                }
            }

            var rootDefaultDir = Path.Combine(_appPaths.DataPath, "root", "default", libName);
            try
            {
                Directory.CreateDirectory(rootDefaultDir);
            }
            catch
            {
                // Ignore folder creation errors
            }

            // Remove unwanted logo or corrupted 0-byte artwork from library root tile so it does not suppress plain text titles or crash BlurHashEncoder
            foreach (var imgName in new[] { "logo.png", "logo.jpg", "folder.png", "folder.jpg", "landscape.png", "landscape.jpg", "backdrop.png", "backdrop.jpg", "banner.png", "banner.jpg", "poster.png", "poster.jpg", "thumb.png", "thumb.jpg" })
            {
                var candidate = Path.Combine(rootDefaultDir, imgName);
                if (!File.Exists(candidate))
                {
                    continue;
                }

                var isLogo = imgName.StartsWith("logo.", StringComparison.OrdinalIgnoreCase);
                var isEmpty = new FileInfo(candidate).Length == 0;
                if (isLogo || isEmpty)
                {
                    try
                    {
                        File.Delete(candidate);
                    }
                    catch
                    {
                        // Ignore cleanup errors
                    }
                }
            }

            // Deploy fallback artwork (poster, backdrop, banner, thumb) to rootDefaultDir for library tiles on home screen
            // Excludes logo.png to ensure movie/show titles are always rendered as crisp text when present
            var fallbackFiles = new[]
            {
                (SrcPrefix: $"{type}_poster", DstName: "poster.png"),
                (SrcPrefix: $"{type}_backdrop", DstName: "backdrop.png"),
                (SrcPrefix: $"{type}_banner", DstName: "banner.png"),
                (SrcPrefix: $"{type}_thumb", DstName: "thumb.png")
            };

            foreach (var (srcPrefix, dstName) in fallbackFiles)
            {
                var candidates = new[]
                {
                    Path.Combine(artworkSubdir, $"{srcPrefix}.png"),
                    Path.Combine(asmDir, $"{srcPrefix}.png"),
                    Path.Combine(asmDir, dstName)
                };

                var found = candidates.FirstOrDefault(File.Exists);
                if (found != null && Directory.Exists(rootDefaultDir))
                {
                    var dst = Path.Combine(rootDefaultDir, dstName);
                    if (!File.Exists(dst) || new FileInfo(dst).Length == 0)
                    {
                        File.Copy(found, dst, overwrite: true);
                    }
                }
            }

            _logger.LogInformation("Ensured library artwork deployed for '{Library}' ({Type})", libName, type);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not ensure library artwork for {Library}", libName);
        }
    }
}
