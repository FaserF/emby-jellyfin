using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Jellyfin.Plugin.Emby.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Providers;

/// <summary>
/// Local metadata provider reading Emby-federated NFO files directly so libraries with
/// built-in NFO readers disabled still populate season/episode numbers, titles, overviews,
/// and provider IDs without locking items against remote enrichment.
/// </summary>
public abstract class AbstractEmbyLocalNfoProvider<TItem> : ILocalMetadataProvider<TItem>, IHasItemChangeMonitor, IHasOrder
    where TItem : BaseItem, new()
{
    private static readonly Regex SeasonEpisodeRegex = new(
        @"S(?<season>\d{1,2})E(?<episode>\d{1,4})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ILogger _logger;

    protected AbstractEmbyLocalNfoProvider(ILogger logger)
    {
        _logger = logger;
    }

    public string Name => "Emby (Local NFO)";

    public int Order => 5;

    internal static bool IsEmbyManagedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (path.Contains("[AnimeKai-Fill]", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("[AnimeKai-EN-Dub]", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return path.Contains("[EmbyEpisode-", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("[EmbySeries-", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("[EmbyMovie-", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("/emby/profiles/", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"\emby\profiles\", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? ResolveNfoPath(string? itemPath)
    {
        if (!IsEmbyManagedPath(itemPath))
        {
            return null;
        }

        if (typeof(TItem) == typeof(Series))
        {
            var candidate = Path.Combine(itemPath!, "tvshow.nfo");
            return File.Exists(candidate) ? candidate : null;
        }

        if (typeof(TItem) == typeof(Movie))
        {
            var dir = Path.GetDirectoryName(itemPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                var movieNfo = Path.Combine(dir, "movie.nfo");
                if (File.Exists(movieNfo))
                {
                    return movieNfo;
                }
            }

            var sidecar = Path.ChangeExtension(itemPath!, ".nfo");
            return File.Exists(sidecar) ? sidecar : null;
        }

        if (typeof(TItem) == typeof(Episode))
        {
            var sidecar = Path.ChangeExtension(itemPath!, ".nfo");
            return File.Exists(sidecar) ? sidecar : null;
        }

        return null;
    }

    public bool HasChanged(BaseItem item, IDirectoryService directoryService)
    {
        var nfoPath = ResolveNfoPath(item.Path);
        return nfoPath != null && File.GetLastWriteTimeUtc(nfoPath) > item.DateLastSaved;
    }

    public Task<MetadataResult<TItem>> GetMetadata(ItemInfo info, IDirectoryService directoryService, CancellationToken cancellationToken)
    {
        var result = new MetadataResult<TItem>();
        var nfoPath = ResolveNfoPath(info.Path);
        if (string.IsNullOrWhiteSpace(nfoPath))
        {
            return Task.FromResult(result);
        }

        try
        {
            var doc = XDocument.Load(nfoPath);
            var root = doc.Root;
            if (root == null)
            {
                return Task.FromResult(result);
            }

            var item = new TItem();
            if (!ApplyXmlToItem(item, root, info.Path))
            {
                return Task.FromResult(result);
            }

            // Never honor <lockdata>true</lockdata> here so remote fetchers can still enrich artwork/localized metadata.
            item.IsLocked = false;
            result.Item = item;
            result.HasMetadata = true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _logger.LogDebug(ex, "Emby LocalNFO: NFO disappeared before read at {Path}", nfoPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Emby LocalNFO: Failed to parse NFO at {Path}", nfoPath);
        }

        return Task.FromResult(result);
    }

    internal static bool ApplyXmlToItem(TItem item, XElement root, string? itemPath)
    {
        var rawTitle = GetElementValue(root, "title");
        var year = ParseInt(GetElementValue(root, "year"));
        if (!string.IsNullOrWhiteSpace(rawTitle))
        {
            item.Name = item is Episode
                ? EmbyNfoFormatter.CleanEpisodeTitle(rawTitle)
                : EmbyNfoFormatter.CleanTitle(rawTitle, year);
        }

        var plot = GetElementValue(root, "plot");
        if (!string.IsNullOrWhiteSpace(plot))
        {
            item.Overview = plot.Trim();
        }

        if (year.HasValue)
        {
            item.ProductionYear = year.Value;
        }

        var dateStr = GetElementValue(root, "aired") ?? GetElementValue(root, "premiered");
        if (!string.IsNullOrWhiteSpace(dateStr) &&
            DateTime.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDate))
        {
            item.PremiereDate = parsedDate;
            item.ProductionYear ??= parsedDate.Year;
        }

        ApplyProviderIds(item, root, itemPath);

        if (item is Episode ep)
        {
            var season = ParseInt(GetElementValue(root, "season"));
            var episode = ParseInt(GetElementValue(root, "episode"));
            if ((!season.HasValue || !episode.HasValue) && !string.IsNullOrWhiteSpace(itemPath))
            {
                var match = SeasonEpisodeRegex.Match(Path.GetFileName(itemPath));
                if (match.Success)
                {
                    season ??= ParseInt(match.Groups["season"].Value);
                    episode ??= ParseInt(match.Groups["episode"].Value);
                }
            }

            ep.ParentIndexNumber = season;
            ep.IndexNumber = episode;
        }

        return !string.IsNullOrWhiteSpace(item.Name) ||
               !string.IsNullOrWhiteSpace(item.Overview) ||
               item.ProviderIds.Count > 0 ||
               (item is Episode e && (e.ParentIndexNumber.HasValue || e.IndexNumber.HasValue));
    }

    private static void ApplyProviderIds(TItem item, XElement root, string? itemPath)
    {
        foreach (var uid in root.Elements("uniqueid"))
        {
            var type = uid.Attribute("type")?.Value?.Trim();
            var value = uid.Value?.Trim();
            if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            switch (type.ToLowerInvariant())
            {
                case "tmdb":
                    item.SetProviderId(MetadataProvider.Tmdb, value);
                    break;
                case "tvdb":
                    item.SetProviderId(MetadataProvider.Tvdb, value);
                    break;
                case "imdb":
                    item.SetProviderId(MetadataProvider.Imdb, value);
                    break;
                case "embyseries":
                    EmbyIdKeys.SetSeriesId(item, value);
                    break;
                case "embyepisode":
                    EmbyIdKeys.SetEpisodeId(item, value);
                    break;
                case "embymovie":
                    EmbyIdKeys.SetMovieId(item, value);
                    break;
            }
        }

        if (GetElementValue(root, "tmdbid") is { } tmdb && !item.ProviderIds.ContainsKey(MetadataProvider.Tmdb.ToString()))
        {
            item.SetProviderId(MetadataProvider.Tmdb, tmdb);
        }

        if (GetElementValue(root, "tvdbid") is { } tvdb && !item.ProviderIds.ContainsKey(MetadataProvider.Tvdb.ToString()))
        {
            item.SetProviderId(MetadataProvider.Tvdb, tvdb);
        }

        if (GetElementValue(root, "imdb_id") is { } imdb && !item.ProviderIds.ContainsKey(MetadataProvider.Imdb.ToString()))
        {
            item.SetProviderId(MetadataProvider.Imdb, imdb);
        }

        if (EmbyIdKeys.GetItemId(item.ProviderIds) == null)
        {
            if (item is Series)
            {
                if (EmbyIdKeys.ExtractSeriesIdFromPath(itemPath) is { } sid)
                {
                    EmbyIdKeys.SetSeriesId(item, sid);
                }
            }
            else if (item is Episode)
            {
                if (EmbyIdKeys.ExtractItemIdFromPath(itemPath) is { } eid)
                {
                    EmbyIdKeys.SetEpisodeId(item, eid);
                }
            }
            else if (item is Movie)
            {
                if (EmbyIdKeys.ExtractItemIdFromPath(itemPath) is { } mid)
                {
                    EmbyIdKeys.SetMovieId(item, mid);
                }
            }
        }
    }

    private static string? GetElementValue(XElement root, string name)
    {
        var val = root.Element(name)?.Value?.Trim();
        return string.IsNullOrWhiteSpace(val) ? null : val;
    }

    private static int? ParseInt(string? raw) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
}

public sealed class EmbyLocalSeriesProvider : AbstractEmbyLocalNfoProvider<Series>
{
    public EmbyLocalSeriesProvider(ILogger<EmbyLocalSeriesProvider> logger) : base(logger) { }
}

public sealed class EmbyLocalEpisodeProvider : AbstractEmbyLocalNfoProvider<Episode>
{
    public EmbyLocalEpisodeProvider(ILogger<EmbyLocalEpisodeProvider> logger) : base(logger) { }
}

public sealed class EmbyLocalMovieProvider : AbstractEmbyLocalNfoProvider<Movie>
{
    public EmbyLocalMovieProvider(ILogger<EmbyLocalMovieProvider> logger) : base(logger) { }
}
