using System.Net;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Emby.Common;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Common;

public static partial class CrossSourceDeduplicator
{
    private static readonly Regex TmdbTagRegex = new(@"\[tmdbid-(\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TvdbTagRegex = new(@"\[tvdbid-(\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ImdbTagRegex = new(@"\[imdbid-(tt\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SeasonEpRegex = new(@"S(\d{1,3})E(\d{1,4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BracketTagRegex = new(@"\s*\[[^\]]+\]", RegexOptions.Compiled);
    private static readonly Regex RepeatedYearSuffixRegex = new(@"(?:\s*\((\d{4})\))+\s*$", RegexOptions.Compiled);
    private static readonly Regex NfoTmdbRegex = new(@"<(?:tmdbid|uniqueid[^>]+type=""tmdb""[^>]*)>\s*(\d+)\s*</", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoTvdbRegex = new(@"<(?:tvdbid|uniqueid[^>]+type=""tvdb""[^>]*)>\s*(\d+)\s*</", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoImdbRegex = new(@"<(?:imdbid|imdb|uniqueid[^>]+type=""imdb""[^>]*)>\s*(tt\d+)\s*</", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoIgnoredBlocksRegex = new(@"<(?:fileinfo|streamdetails|actor|audio|subtitle|video|credits|director)\b[\s\S]*?</(?:fileinfo|streamdetails|actor|audio|subtitle|video|credits|director)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoTitleRegex = new(@"<(?:title|originaltitle)>\s*([^<]+?)\s*</(?:title|originaltitle)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoAudioBlockRegex = new(@"<audio>([\s\S]*?)</audio>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NfoLangTagRegex = new(@"<language>\s*([^<\s]+)\s*</language>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Scores a directory or episode NFO by audio language preference (Dual DE+EN > EN/DE > known non-und > und/unknown) and video resolution.
    /// </summary>
    public static int ScoreDirectoryNfo(string dirOrFile)
    {
        try
        {
            var nfoPath = Directory.Exists(dirOrFile)
                ? Directory.EnumerateFiles(dirOrFile, "*.nfo", SearchOption.TopDirectoryOnly).FirstOrDefault()
                : (File.Exists(Path.ChangeExtension(dirOrFile, ".nfo")) ? Path.ChangeExtension(dirOrFile, ".nfo") : null);

            if (string.IsNullOrWhiteSpace(nfoPath) || !File.Exists(nfoPath))
            {
                return 0;
            }

            var xml = File.ReadAllText(nfoPath);
            return ScoreNfoXml(xml);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Scores raw NFO XML content by audio language preference (Dual DE+EN > EN/DE > known non-und > und/unknown) and video resolution.
    /// </summary>
    public static int ScoreNfoXml(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return 0;
        }

        var hasDe = false;
        var hasEn = false;
        var hasKnownLang = false;

        var audioMatches = NfoAudioBlockRegex.Matches(xml);
        if (audioMatches.Count > 0)
        {
            foreach (Match am in audioMatches)
            {
                var lm = NfoLangTagRegex.Match(am.Groups[1].Value);
                if (lm.Success)
                {
                    ClassifyLanguage(lm.Groups[1].Value, ref hasDe, ref hasEn, ref hasKnownLang);
                }
            }
        }
        else
        {
            foreach (Match lm in NfoLangTagRegex.Matches(xml))
            {
                ClassifyLanguage(lm.Groups[1].Value, ref hasDe, ref hasEn, ref hasKnownLang);
            }
        }

        // Dual DE+EN > EN > DE > other known language (e.g. jpn) > und/empty.
        var langScore = (hasDe && hasEn) ? 400
            : hasEn ? 320
            : hasDe ? 300
            : hasKnownLang ? 100
            : 0;

        var resScore = 0;
        var heightMatch = Regex.Match(xml, @"<height>\s*(\d+)\s*</height>", RegexOptions.IgnoreCase);
        if (heightMatch.Success && int.TryParse(heightMatch.Groups[1].Value, out var h))
        {
            resScore = h >= 2100 ? 40 : h >= 1000 ? 30 : h >= 700 ? 20 : 10;
        }

        return langScore + resScore;
    }

    private static void ClassifyLanguage(string rawLang, ref bool hasDe, ref bool hasEn, ref bool hasKnownLang)
    {
        var lang = rawLang.Trim().ToLowerInvariant();
        if (lang is "und" or "unknown" or "zxx" or "mul" or "")
        {
            return;
        }

        hasKnownLang = true;
        if (lang is "deu" or "ger" or "de")
        {
            hasDe = true;
        }
        else if (lang is "eng" or "en")
        {
            hasEn = true;
        }
    }

    private static int ScoreSeriesQuality(string dir, Dictionary<(int Season, int Episode), List<string>> episodes)
    {
        var best = ScoreDirectoryNfo(dir);
        if (best >= 300)
        {
            return best;
        }

        var checkedCount = 0;
        foreach (var files in episodes.Values)
        {
            foreach (var f in files)
            {
                var s = ScoreDirectoryNfo(f);
                if (s > best)
                {
                    best = s;
                }

                checkedCount++;
                if (checkedCount >= 5)
                {
                    return best;
                }
            }
        }

        return best;
    }

    private static bool HasRichTvShowNfo(string dir)
    {
        try
        {
            var nfo = Path.Combine(dir, "tvshow.nfo");
            if (!File.Exists(nfo))
            {
                return false;
            }

            var xml = File.ReadAllText(nfo);
            return xml.Contains("<plot>", StringComparison.OrdinalIgnoreCase) ||
                   xml.Contains("<thumb", StringComparison.OrdinalIgnoreCase) ||
                   xml.Contains("<tmdbid>", StringComparison.OrdinalIgnoreCase) ||
                   xml.Contains("<tvdbid>", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<(int Season, int Episode), List<string>> IndexEpisodes(string seriesDir, bool includeRealVideos)
    {
        var map = new Dictionary<(int Season, int Episode), List<string>>();
        foreach (var file in Directory.EnumerateFiles(seriesDir, "*.*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(file);
            var isStrm = string.Equals(ext, ".strm", StringComparison.OrdinalIgnoreCase);
            var isReal = VideoExtensions.Contains(ext);
            if (!isStrm && !(includeRealVideos && isReal))
            {
                continue;
            }

            var match = SeasonEpRegex.Match(Path.GetFileNameWithoutExtension(file));
            if (!match.Success)
            {
                continue;
            }

            if (int.TryParse(match.Groups[1].Value, out var s) && int.TryParse(match.Groups[2].Value, out var e))
            {
                var key = (s, e);
                if (!map.TryGetValue(key, out var list))
                {
                    list = new List<string>();
                    map[key] = list;
                }

                list.Add(file);
            }
        }

        return map;
    }

    private static string NormalizeDedupTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var decoded = WebUtility.HtmlDecode(title);
        var collapsed = decoded.Replace("'", string.Empty).Replace("\u2019", string.Empty).Replace("&", " ");
        return LocalLibraryMatcher.NormalizeTitle(collapsed);
    }

    internal static string StripTrailingYears(string titleWithoutTags, out string? extractedYear)
    {
        var match = RepeatedYearSuffixRegex.Match(titleWithoutTags);
        extractedYear = match.Success && match.Groups[1].Captures.Count > 0
            ? match.Groups[1].Captures[0].Value
            : null;
        return RepeatedYearSuffixRegex.Replace(titleWithoutTags, string.Empty).Trim();
    }

    private static void AddTitleKeys(HashSet<string> keys, string rawTitle, bool isMovie, string? year)
    {
        var withoutTags = BracketTagRegex.Replace(rawTitle, string.Empty).Trim();
        var titleOnly = StripTrailingYears(withoutTags, out var matchedYear);
        var effectiveYear = !string.IsNullOrWhiteSpace(year) ? year : matchedYear;
        var normTitle = NormalizeDedupTitle(titleOnly);

        if (!string.IsNullOrWhiteSpace(normTitle))
        {
            if (isMovie && !string.IsNullOrWhiteSpace(effectiveYear))
            {
                keys.Add($"title:{normTitle}:{effectiveYear}");
            }

            keys.Add($"title:{normTitle}");
        }

        // Only emit prefix before trailing " - Subtitle" for movies (never for TV series, so spin-offs like
        // "Rick and Morty - The Anime" or "The Terminal List - Dark Wolf" never collide with the parent series).
        if (isMovie)
        {
            var lastDash = titleOnly.LastIndexOf(" - ", StringComparison.Ordinal);
            if (lastDash > 10)
            {
                var prefix = NormalizeDedupTitle(titleOnly[..lastDash]);
                if (prefix.Length >= 10)
                {
                    keys.Add($"title:{prefix}");
                }
            }
        }
    }

    internal static List<string> ExtractIdentityKeys(string dirPathOrFolderName, bool isMovie)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var isExistingDir = Directory.Exists(dirPathOrFolderName);
        var folderName = isExistingDir ? Path.GetFileName(dirPathOrFolderName) : dirPathOrFolderName;

        var tmdb = TmdbTagRegex.Match(folderName);
        if (tmdb.Success) keys.Add($"tmdb:{tmdb.Groups[1].Value}");
        var tvdb = TvdbTagRegex.Match(folderName);
        if (tvdb.Success) keys.Add($"tvdb:{tvdb.Groups[1].Value}");
        var imdb = ImdbTagRegex.Match(folderName);
        if (imdb.Success) keys.Add($"imdb:{imdb.Groups[1].Value.ToLowerInvariant()}");

        var withoutTags = BracketTagRegex.Replace(folderName, string.Empty).Trim();
        _ = StripTrailingYears(withoutTags, out var year);
        AddTitleKeys(keys, folderName, isMovie, year);

        if (isExistingDir)
        {
            try
            {
                var nfoFile = Path.Combine(dirPathOrFolderName, isMovie ? "movie.nfo" : "tvshow.nfo");
                if (!File.Exists(nfoFile))
                {
                    nfoFile = Directory.EnumerateFiles(dirPathOrFolderName, "*.nfo", SearchOption.TopDirectoryOnly).FirstOrDefault() ?? string.Empty;
                }

                if (!string.IsNullOrWhiteSpace(nfoFile) && File.Exists(nfoFile))
                {
                    var xml = File.ReadAllText(nfoFile);
                    var nTmdb = NfoTmdbRegex.Match(xml);
                    if (nTmdb.Success) keys.Add($"tmdb:{nTmdb.Groups[1].Value}");
                    var nTvdb = NfoTvdbRegex.Match(xml);
                    if (nTvdb.Success) keys.Add($"tvdb:{nTvdb.Groups[1].Value}");
                    var nImdb = NfoImdbRegex.Match(xml);
                    if (nImdb.Success) keys.Add($"imdb:{nImdb.Groups[1].Value.ToLowerInvariant()}");

                    // Strip nested <fileinfo>/<audio>/<subtitle>/<video>/<actor> blocks so track titles like "SUBRIP" or "Forced" never become media identity keys.
                    var topLevelXml = NfoIgnoredBlocksRegex.Replace(xml, string.Empty);
                    foreach (Match tm in NfoTitleRegex.Matches(topLevelXml))
                    {
                        AddTitleKeys(keys, tm.Groups[1].Value, isMovie, year);
                    }
                }
            }
            catch
            {
                // Ignore transient NFO read errors
            }
        }

        return keys.ToList();
    }

    internal static void DeleteStrmAndNfo(string strmPath, ILogger? logger)
    {
        try
        {
            if (File.Exists(strmPath)) File.Delete(strmPath);
            var nfo = Path.ChangeExtension(strmPath, ".nfo");
            if (File.Exists(nfo)) File.Delete(nfo);
            var thumb = Path.ChangeExtension(strmPath, null) + "-thumb.jpg";
            if (File.Exists(thumb)) File.Delete(thumb);
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Could not delete duplicate strm {Path}", strmPath);
        }
    }

    internal static bool HaveConflictingStrongIds(IReadOnlyCollection<string> keysA, IReadOnlyCollection<string> keysB)
    {
        foreach (var prefix in new[] { "tmdb:", "tvdb:", "imdb:" })
        {
            var setA = keysA.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var setB = keysB.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (setA.Count > 0 && setB.Count > 0 && !setA.Overlaps(setB))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsStreamHubPath(string path, string streamHubRoot)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normPath = path.Replace('\\', '/').TrimEnd('/');
        if (normPath.Contains("/streams/dexter", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(streamHubRoot))
        {
            return false;
        }

        var normHub = streamHubRoot.Replace('\\', '/').TrimEnd('/');
        return normPath.StartsWith(normHub, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsTrailerStrm(string filePath)
    {
        var name = Path.GetFileName(filePath);
        return name.Equals("trailer.strm", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith("-trailer.strm", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".trailer.strm", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(" trailer.strm", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryUpgradeDuplicateEpisode(
        Dictionary<(int Season, int Episode), List<string>> masterEpisodeMap,
        (int Season, int Episode) epKey,
        List<string> loserStrmFiles,
        bool canReplaceMaster,
        bool qualityLanguageFirst,
        ILogger? logger)
    {
        if (!canReplaceMaster || !qualityLanguageFirst || !masterEpisodeMap.TryGetValue(epKey, out var masterFiles))
        {
            return false;
        }

        if (masterFiles.Any(f => VideoExtensions.Contains(Path.GetExtension(f))))
        {
            return false;
        }

        var masterStrm = masterFiles.FirstOrDefault(f => string.Equals(Path.GetExtension(f), ".strm", StringComparison.OrdinalIgnoreCase));
        var bestLoser = loserStrmFiles
            .OrderByDescending(ScoreDirectoryNfo)
            .FirstOrDefault();
        if (masterStrm == null || bestLoser == null)
        {
            return false;
        }

        var masterScore = ScoreDirectoryNfo(masterStrm);
        var loserScore = ScoreDirectoryNfo(bestLoser);
        if (loserScore <= masterScore)
        {
            return false;
        }

        try
        {
            File.Move(bestLoser, masterStrm, overwrite: true);
            var srcNfo = Path.ChangeExtension(bestLoser, ".nfo");
            var destNfo = Path.ChangeExtension(masterStrm, ".nfo");
            if (File.Exists(srcNfo))
            {
                File.Move(srcNfo, destNfo, overwrite: true);
            }

            logger?.LogInformation(
                "Dedup: upgraded episode S{Season:D2}E{Episode:D2} at '{Dest}' (score {OldScore} -> {NewScore})",
                epKey.Season, epKey.Episode, masterStrm, masterScore, loserScore);
            return true;
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Could not upgrade episode {Dest} from {Src}", masterStrm, bestLoser);
            return false;
        }
    }

    private static bool DeleteIfEmptySeriesDir(string seriesDir)
    {
        if (!Directory.Exists(seriesDir)) return false;
        var hasMedia = Directory.EnumerateFiles(seriesDir, "*.*", SearchOption.AllDirectories)
            .Any(f => (string.Equals(Path.GetExtension(f), ".strm", StringComparison.OrdinalIgnoreCase) &&
                       !IsTrailerStrm(f)) ||
                      VideoExtensions.Contains(Path.GetExtension(f)));
        if (hasMedia) return false;

        try
        {
            Directory.Delete(seriesDir, recursive: true);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
