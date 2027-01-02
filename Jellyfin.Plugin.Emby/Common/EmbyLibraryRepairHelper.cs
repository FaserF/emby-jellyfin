using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Common;

/// <summary>
/// Automatically repairs corrupted Emby-federated episode and movie NFOs across all libraries:
/// cleans <c>SxxEyy - </c> prefixes and <c>[EmbyEpisode-...]</c> tags from titles, removes generic
/// locked titles, aligns mismatched <c>&lt;season&gt;</c>/<c>&lt;episode&gt;</c> tags, and prunes
/// duplicate absolute-numbered <c>[EmbyEpisode-...]</c> leaks (e.g. S1E26..S1E85 or S04E01 - S1E51).
/// Never deletes real video files (.mkv, .mp4, etc.).
/// </summary>
public static class EmbyLibraryRepairHelper
{
    public sealed record RepairSummary(int RepairedNfos, int RemovedDuplicateStrms);

    private static readonly Regex SeasonDirRegex = new(@"^Season\s+(?<season>\d{1,3})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SeasonEpRegex = new(@"S(?<season>\d{1,2})E(?<episode>\d{1,4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PrefixLeakRegex = new(@"^S\d{1,2}E\d{1,4}\s*-\s*S1E\d{1,4}\s*-", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record EpisodeEntry(
        string MediaPath,
        string NfoPath,
        bool IsEmbyStrm,
        int DirSeason,
        int FileSeason,
        int FileEpisode,
        string? Title,
        string? TvdbId,
        bool HasPrefixLeak);

    public static RepairSummary RepairAllLibraries(
        IEnumerable<string> tvRoots,
        IEnumerable<string> movieRoots,
        ILogger? logger = null)
    {
        var repaired = 0;
        var removed = 0;

        foreach (var root in tvRoots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            IEnumerable<string> showDirs;
            try { showDirs = Directory.GetDirectories(root); }
            catch (IOException) { continue; }

            foreach (var showDir in showDirs)
            {
                var (r, d) = RepairSeriesDirectory(showDir, logger);
                repaired += r;
                removed += d;
            }
        }

        foreach (var root in movieRoots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            IEnumerable<string> movieDirs;
            try { movieDirs = Directory.GetDirectories(root); }
            catch (IOException) { continue; }

            foreach (var movieDir in movieDirs)
            {
                repaired += RepairMovieNfo(Path.Combine(movieDir, "movie.nfo"), logger);
            }
        }

        if (repaired > 0 || removed > 0)
        {
            logger?.LogInformation(
                "EmbyLibraryRepairHelper: repaired {Repaired} NFO(s), removed {Removed} misplaced duplicate Emby .strm file(s).",
                repaired, removed);
        }

        return new RepairSummary(repaired, removed);
    }

    public static (int RepairedNfos, int RemovedDuplicates) RepairSeriesDirectory(string seriesDir, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(seriesDir) || !Directory.Exists(seriesDir))
        {
            return (0, 0);
        }

        var repaired = 0;
        var removed = 0;
        var entries = new List<EpisodeEntry>();

        IEnumerable<string> seasonDirs;
        try { seasonDirs = Directory.GetDirectories(seriesDir); }
        catch (IOException) { return (0, 0); }

        foreach (var seasonDir in seasonDirs)
        {
            var sMatch = SeasonDirRegex.Match(Path.GetFileName(seasonDir));
            if (!sMatch.Success || !int.TryParse(sMatch.Groups["season"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dirSeason) || dirSeason < 1)
            {
                continue;
            }

            IEnumerable<string> files;
            try { files = Directory.GetFiles(seasonDir); }
            catch (IOException) { continue; }

            foreach (var file in files)
            {
                var ext = Path.GetExtension(file);
                if (!ext.Equals(".strm", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".avi", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".m4v", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var fileName = Path.GetFileName(file);
                var m = SeasonEpRegex.Match(fileName);
                if (!m.Success)
                {
                    continue;
                }

                var fileSeason = int.Parse(m.Groups["season"].Value, CultureInfo.InvariantCulture);
                var fileEpisode = int.Parse(m.Groups["episode"].Value, CultureInfo.InvariantCulture);
                var isEmbyStrm = ext.Equals(".strm", StringComparison.OrdinalIgnoreCase) &&
                                 fileName.Contains("[EmbyEpisode-", StringComparison.OrdinalIgnoreCase);
                var nfoPath = Path.ChangeExtension(file, ".nfo");

                var (nfoChanged, title, tvdbId) = isEmbyStrm
                    ? RepairEpisodeNfo(nfoPath, dirSeason, fileEpisode, logger)
                    : ReadEpisodeNfoMeta(nfoPath);
                if (nfoChanged)
                {
                    repaired++;
                }

                entries.Add(new EpisodeEntry(
                    file,
                    nfoPath,
                    isEmbyStrm,
                    dirSeason,
                    fileSeason,
                    fileEpisode,
                    title,
                    tvdbId,
                    PrefixLeakRegex.IsMatch(fileName)));
            }
        }

        // Remove misplaced EmbyEpisode duplicate leaks (e.g. S1E26..S1E85 or S04E01 - S1E51)
        // when the exact same episode (by tvdbid or cleaned non-generic title) already exists in a canonical split season.
        var toDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byTvdb = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.TvdbId))
            .GroupBy(e => e.TvdbId!, StringComparer.OrdinalIgnoreCase);

        foreach (var g in byTvdb)
        {
            MarkDuplicateLeaks(g.ToList(), toDelete);
        }

        var byTitle = entries
            .Select(e => (Entry: e, Key: NormalizeTitleKey(e.Title)))
            .Where(x => x.Key.Length >= 4 && !EmbyNfoFormatter.IsGenericEpisodeTitle(x.Entry.Title))
            .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var g in byTitle)
        {
            MarkDuplicateLeaks(g.Select(x => x.Entry).ToList(), toDelete);
        }

        foreach (var path in toDelete)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    removed++;
                }

                var nfo = Path.ChangeExtension(path, ".nfo");
                if (File.Exists(nfo)) File.Delete(nfo);

                var thumb = Path.ChangeExtension(path, null) + "-thumb.jpg";
                if (File.Exists(thumb)) File.Delete(thumb);

                logger?.LogInformation("Removed misplaced duplicate Emby episode: {Path}", path);
            }
            catch (IOException ex)
            {
                logger?.LogDebug(ex, "Could not delete duplicate Emby episode {Path}", path);
            }
        }

        return (repaired, removed);
    }

    private static void MarkDuplicateLeaks(List<EpisodeEntry> group, HashSet<string> toDelete)
    {
        if (group.Count < 2)
        {
            return;
        }

        // Only prune duplicates when at least one entry is a leaked EmbyEpisode file (S1E* prefix leak or high S1 episode).
        var hasCanonical = group.Any(e => !e.IsEmbyStrm || (!e.HasPrefixLeak && e.DirSeason >= 2));
        if (!hasCanonical)
        {
            return;
        }

        var winner = group
            .OrderBy(e => e.IsEmbyStrm ? 1 : 0)
            .ThenBy(e => e.HasPrefixLeak ? 1 : 0)
            .ThenByDescending(e => e.DirSeason >= 2 ? 1 : 0)
            .ThenBy(e => e.FileEpisode)
            .First();

        foreach (var e in group)
        {
            if (!e.IsEmbyStrm || string.Equals(e.MediaPath, winner.MediaPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (e.HasPrefixLeak || (e.DirSeason == 1 && winner.DirSeason >= 2))
            {
                toDelete.Add(e.MediaPath);
            }
        }
    }

    public static (bool Changed, string? Title, string? TvdbId) RepairEpisodeNfo(
        string nfoPath,
        int expectedSeason,
        int expectedEpisode,
        ILogger? logger = null)
    {
        if (!File.Exists(nfoPath))
        {
            return (false, null, null);
        }

        try
        {
            var raw = File.ReadAllText(nfoPath, Encoding.UTF8);
            var doc = XDocument.Parse(raw);
            var root = doc.Root;
            if (root == null || !root.Name.LocalName.Equals("episodedetails", StringComparison.OrdinalIgnoreCase))
            {
                return (false, null, null);
            }

            var changed = false;
            var titleEl = root.Element("title");
            string? finalTitle = titleEl?.Value?.Trim();

            if (titleEl != null && !string.IsNullOrWhiteSpace(titleEl.Value))
            {
                var cleaned = EmbyNfoFormatter.CleanEpisodeTitle(titleEl.Value);
                if (EmbyNfoFormatter.IsGenericEpisodeTitle(cleaned))
                {
                    titleEl.Remove();
                    finalTitle = null;
                    changed = true;
                }
                else if (!string.Equals(cleaned, titleEl.Value.Trim(), StringComparison.Ordinal))
                {
                    titleEl.Value = cleaned;
                    finalTitle = cleaned;
                    changed = true;
                }
            }

            var seasonEl = root.Element("season");
            if (seasonEl != null && expectedSeason >= 1 &&
                int.TryParse(seasonEl.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sVal) &&
                sVal != expectedSeason)
            {
                seasonEl.Value = expectedSeason.ToString(CultureInfo.InvariantCulture);
                changed = true;
            }

            var epEl = root.Element("episode");
            if (epEl != null && expectedEpisode >= 1 &&
                int.TryParse(epEl.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var eVal) &&
                eVal != expectedEpisode)
            {
                epEl.Value = expectedEpisode.ToString(CultureInfo.InvariantCulture);
                changed = true;
            }

            if (DeduplicateNfoChapters(root))
            {
                changed = true;
            }

            if (changed)
            {
                var updated = (doc.Declaration?.ToString() ?? "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>")
                    + Environment.NewLine + doc;
                File.WriteAllText(nfoPath, updated, new UTF8Encoding(false));
                logger?.LogDebug("Repaired episode NFO {Path}", nfoPath);
            }

            var tvdbId = root.Element("tvdbid")?.Value?.Trim()
                ?? root.Elements("uniqueid").FirstOrDefault(e => string.Equals((string?)e.Attribute("type"), "tvdb", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
            return (changed, finalTitle, tvdbId);
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
        {
            return (false, null, null);
        }
    }

    internal static int RepairMovieNfo(string nfoPath, ILogger? logger = null)
    {
        if (!File.Exists(nfoPath))
        {
            return 0;
        }

        try
        {
            var doc = XDocument.Load(nfoPath);
            var root = doc.Root;
            if (root == null || !root.Name.LocalName.Equals("movie", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            var changed = DeduplicateNfoChapters(root);
            var titleEl = root.Element("title");
            if (titleEl != null && !string.IsNullOrWhiteSpace(titleEl.Value))
            {
                var cleaned = EmbyNfoFormatter.CleanTitle(titleEl.Value);
                if (!string.Equals(cleaned, titleEl.Value.Trim(), StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(cleaned))
                {
                    titleEl.Value = cleaned;
                    changed = true;
                }
            }

            if (!changed)
            {
                return 0;
            }

            var updated = (doc.Declaration?.ToString() ?? "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>")
                + Environment.NewLine + doc;
            File.WriteAllText(nfoPath, updated, new UTF8Encoding(false));
            logger?.LogDebug("Repaired movie NFO {Path}", nfoPath);
            return 1;
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
        {
            return 0;
        }
    }

    internal static bool DeduplicateNfoChapters(XElement root)
    {
        var chaptersEl = root.Element("chapters");
        if (chaptersEl == null)
        {
            return false;
        }

        var seen = new HashSet<(long Ticks, string Name)>();
        var toRemove = new List<XElement>();
        foreach (var ch in chaptersEl.Elements("chapter"))
        {
            var ticksRaw = ch.Element("startpositionticks")?.Value?.Trim();
            _ = long.TryParse(ticksRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks);
            var name = ch.Element("name")?.Value?.Trim() ?? string.Empty;
            if (!seen.Add((ticks, name)))
            {
                toRemove.Add(ch);
            }
        }

        if (toRemove.Count == 0)
        {
            return false;
        }

        foreach (var dup in toRemove)
        {
            dup.Remove();
        }

        return true;
    }

    private static (bool Changed, string? Title, string? TvdbId) ReadEpisodeNfoMeta(string nfoPath)
    {
        if (!File.Exists(nfoPath))
        {
            return (false, null, null);
        }

        try
        {
            var doc = XDocument.Load(nfoPath);
            var root = doc.Root;
            if (root == null) return (false, null, null);
            var title = root.Element("title")?.Value?.Trim();
            var tvdb = root.Element("tvdbid")?.Value?.Trim()
                ?? root.Elements("uniqueid").FirstOrDefault(e => string.Equals((string?)e.Attribute("type"), "tvdb", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
            return (false, title, tvdb);
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
        {
            return (false, null, null);
        }
    }

    private static string NormalizeTitleKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var cleaned = EmbyNfoFormatter.CleanEpisodeTitle(raw).ToLowerInvariant();
        return Regex.Replace(cleaned, @"[^a-z0-9]+", string.Empty);
    }
}
