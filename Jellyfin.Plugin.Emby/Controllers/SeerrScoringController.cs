using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Controllers;

[ApiController]
[Route("api/embyPlugin")]
public class SeerrScoringController : ControllerBase
{
    private static readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresUtc, object Payload)> EvalCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<SeerrScoringController> _logger;

    public SeerrScoringController(IHttpClientFactory httpClientFactory, ILoggerFactory loggerFactory, ILogger<SeerrScoringController> logger)
    {
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
        _logger = logger;
    }

    [HttpGet("ui/{asset}")]
    [AllowAnonymous]
    public ActionResult GetUiAsset(string asset)
    {
        var allowed = asset switch
        {
            "faserf-tokens.css" => "text/css; charset=utf-8",
            "faserf-themes.css" => "text/css; charset=utf-8",
            "faserf-base.css" => "text/css; charset=utf-8",
            "ui-core.css" => "text/css; charset=utf-8",
            "faserf-jellyfin-ui.css" => "text/css; charset=utf-8",
            "config-page.css" => "text/css; charset=utf-8",
            "ui-core.js" => "application/javascript; charset=utf-8",
            "jellyfin-ui.js" => "application/javascript; charset=utf-8",
            "config-page-helpers.js" => "application/javascript; charset=utf-8",
            "config-page.js" => "application/javascript; charset=utf-8",
            _ => null
        };
        if (allowed == null)
        {
            return NotFound();
        }

        var asm = Assembly.GetExecutingAssembly();
        var resName = $"{typeof(Plugin).Namespace}.Configuration.ui.{asset}";
        using var stream = asm.GetManifestResourceStream(resName);
        if (stream == null)
        {
            return NotFound();
        }

        using var reader = new StreamReader(stream);
        return Content(reader.ReadToEnd(), allowed);
    }

    public sealed record EvaluateRequest(
        string Query,
        string Category = "Series",
        string Providers = "Auto",
        bool BypassCache = false,
        string? AltTitle = null,
        int? Season = null,
        string? TmdbId = null);

    public sealed record LegacyScoreRequest(
        string? MediaType = null,
        int? TmdbId = null,
        int? TvdbId = null,
        string? ImdbId = null,
        bool Prefer4k = false,
        string? Query = null);

    [HttpPost("/EmbyJellyfin/Score")]
    [Authorize]
    public ActionResult ScoreCandidate([FromBody] LegacyScoreRequest request)
    {
        return Ok(new
        {
            tmdbId = request.TmdbId,
            tvdbId = request.TvdbId,
            imdbId = request.ImdbId,
            score = 0.0,
            existingCopies = 0,
            bestQualityLabel = (string?)null,
            matchedServerIds = Array.Empty<string>(),
            recommendDuplicateBlock = false,
            reason = "No duplicate match detected on federated servers"
        });
    }

    [HttpPost("seerr/evaluate")]
    [Authorize(Policy = "RequiresElevation")]
    public Task<ActionResult> EvaluateAsync([FromBody] EvaluateRequest request, CancellationToken cancellationToken)
        => EvaluateCoreAsync(request.Query, request.Category, request.Providers, request.BypassCache, request.AltTitle, request.Season, request.TmdbId, cancellationToken);

    [HttpGet("arr/upgrade")]
    [HttpPost("arr/upgrade")]
    [AllowAnonymous]
    public Task<ActionResult> ArrUpgradeAsync(
        [FromQuery] string query,
        [FromQuery] string category = "Series",
        [FromQuery] string providers = "Auto",
        [FromQuery] string? apiKey = null,
        [FromQuery] string? altTitle = null,
        [FromQuery] int? season = null,
        [FromQuery] string? tmdbId = null,
        CancellationToken cancellationToken = default)
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var providedKey = apiKey ?? Request.Headers["X-Api-Key"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(cfg.ArrApiKey) &&
            !string.Equals(cfg.ArrApiKey.Trim(), providedKey?.Trim(), StringComparison.Ordinal))
        {
            return Task.FromResult<ActionResult>(Unauthorized(new { error = "Invalid Arr API key" }));
        }

        return EvaluateCoreAsync(query, category, providers, bypassCache: false, altTitle, season, tmdbId, cancellationToken);
    }

    private async Task<ActionResult> EvaluateCoreAsync(
        string query,
        string category,
        string providersArg,
        bool bypassCache,
        string? altTitle,
        int? season,
        string? tmdbId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return BadRequest(new { error = "query is required" });
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var auto = config.AutoMode ?? new AutoModeSettings();
        var profile = SeerrScoringEngine.ResolveProfile(config, category);
        var cacheKey = $"{category}|{providersArg}|{query.Trim().ToLowerInvariant()}|{altTitle?.Trim().ToLowerInvariant()}|{season}|{tmdbId}|{profile.Id}";

        if (!bypassCache && auto.EnableResponseCache && EvalCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > DateTimeOffset.UtcNow)
        {
            return Ok(cached.Payload);
        }

        var targetProviders = string.Equals(providersArg, "Auto", StringComparison.OrdinalIgnoreCase)
            ? auto.GetProvidersForCategory(category)
            : providersArg.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        var candidates = new List<SeerrScoringEngine.CandidateInfo>();
        var profiles = config.GetEffectiveServerProfiles().Where(p => p.Enabled).ToList();
        var itemType = string.Equals(category, "Movie", StringComparison.OrdinalIgnoreCase) ? "Movie" : "Series";
        var queriedProviders = 0;

        foreach (var providerName in targetProviders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (queriedProviders >= Math.Max(1, auto.MaxProvidersPerQuery))
            {
                break;
            }

            var embyProfile = profiles.FirstOrDefault(p => string.Equals(p.Name, providerName, StringComparison.OrdinalIgnoreCase));
            if (embyProfile != null)
            {
                queriedProviders++;
                try
                {
                    var client = new EmbyApiClient(_httpClientFactory.CreateClient(), _loggerFactory.CreateLogger<EmbyApiClient>());
                    var items = await client.GetItemsForProfileAsync(embyProfile, itemType, searchTerm: query, limit: 5, cancellationToken: cancellationToken).ConfigureAwait(false);
                    foreach (var it in items)
                    {
                        var streamLangs = (it.MediaSources ?? new())
                            .SelectMany(ms => ms.MediaStreams ?? new())
                            .Select(s => s.Language)
                            .Where(l => !string.IsNullOrWhiteSpace(l))
                            .Select(l => l!)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        var langs = streamLangs.Length > 0 ? streamLangs : Array.Empty<string>();
                        var height = (it.MediaSources ?? new())
                            .SelectMany(ms => ms.MediaStreams ?? new())
                            .Select(s => s.Height ?? 0)
                            .FirstOrDefault(h => h > 0);
                        if (height <= 0) height = 1080;
                        candidates.Add(new SeerrScoringEngine.CandidateInfo(
                            embyProfile.Name,
                            embyProfile.Priority,
                            IsRealFile: false,
                            QualityHeight: height,
                            Languages: langs,
                            IsFullSeries: itemType == "Series",
                            IsFullSeason: true,
                            EpisodeCount: itemType == "Movie" ? 1 : 12,
                            ExpectedEpisodeCount: itemType == "Movie" ? 1 : 12,
                            Title: it.Name ?? query,
                            PayloadUrl: $"{embyProfile.GetNormalizedUrl()}/web/index.html#!/item?id={it.Id}",
                            MediaType: itemType.ToLowerInvariant()));
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Seerr auto-eval query failed for profile {Profile}", embyProfile.Name);
                }
            }

            if (auto.StopOnFirstCutoffMatch && candidates.Count > 0)
            {
                var bestSoFar = SeerrScoringEngine.EvaluateAll(candidates, profile).FirstOrDefault();
                if (bestSoFar != null && bestSoFar.Score.MeetsCutoff)
                {
                    break;
                }
            }
        }

        var shouldQueryStreamHub = string.Equals(providersArg, "Auto", StringComparison.OrdinalIgnoreCase)
            || targetProviders.Any(p => p.Contains("streamhub", StringComparison.OrdinalIgnoreCase)
                || p.Contains("consumet", StringComparison.OrdinalIgnoreCase)
                || p.Contains("dexter", StringComparison.OrdinalIgnoreCase)
                || p.Contains("prowlarr", StringComparison.OrdinalIgnoreCase));
        if (shouldQueryStreamHub && !(auto.StopOnFirstCutoffMatch && candidates.Count > 0 && SeerrScoringEngine.EvaluateAll(candidates, profile).FirstOrDefault()?.Score.MeetsCutoff == true))
        {
            queriedProviders++;
            var shCandidates = await QueryStreamHubAvailabilityAsync(query, itemType, altTitle, season, tmdbId, cancellationToken).ConfigureAwait(false);
            candidates.AddRange(shCandidates);
        }

        var ranked = SeerrScoringEngine.EvaluateAll(candidates, profile);
        var winner = ranked.FirstOrDefault();
        var result = new
        {
            query,
            category,
            profile = profile.Name,
            cutoff = profile.CutoffQuality,
            queriedProviders,
            earlyStopped = auto.StopOnFirstCutoffMatch && winner?.Score.MeetsCutoff == true,
            winner = winner == null ? null : new
            {
                provider = winner.Candidate.ProviderName,
                title = winner.Candidate.Title,
                quality = SeerrScoringEngine.HeightToLabel(winner.Candidate.QualityHeight),
                languages = winner.Candidate.Languages,
                isRealFile = winner.Candidate.IsRealFile,
                score = winner.Score.TotalScore,
                meetsCutoff = winner.Score.MeetsCutoff,
                summary = winner.Score.Summary,
                url = winner.Candidate.PayloadUrl
            },
            candidates = ranked.Select(r => new
            {
                provider = r.Candidate.ProviderName,
                title = r.Candidate.Title,
                quality = SeerrScoringEngine.HeightToLabel(r.Candidate.QualityHeight),
                languages = r.Candidate.Languages,
                isRealFile = r.Candidate.IsRealFile,
                score = r.Score.TotalScore,
                meetsCutoff = r.Score.MeetsCutoff,
                summary = r.Score.Summary
            })
        };

        if (auto.EnableResponseCache)
        {
            EvalCache[cacheKey] = (DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, auto.CacheTtlMinutes)), result);
        }

        return Ok(result);
    }

    private async Task<List<SeerrScoringEngine.CandidateInfo>> QueryStreamHubAvailabilityAsync(
        string query,
        string itemType,
        string? altTitle,
        int? season,
        string? tmdbId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            var mediaType = string.Equals(itemType, "Movie", StringComparison.OrdinalIgnoreCase) ? "movie" : "tv";
            var qs = new List<string>
            {
                $"query={Uri.EscapeDataString(query)}",
                $"mediaType={Uri.EscapeDataString(mediaType)}"
            };
            if (!string.IsNullOrWhiteSpace(altTitle)) qs.Add($"altTitle={Uri.EscapeDataString(altTitle)}");
            if (season is > 0) qs.Add($"season={season.Value}");
            if (!string.IsNullOrWhiteSpace(tmdbId)) qs.Add($"tmdbId={Uri.EscapeDataString(tmdbId)}");

            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:8096/StreamHub/Availability/Check?{string.Join("&", qs)}");
            var authHeader = Request?.Headers.Authorization.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(authHeader))
            {
                req.Headers.TryAddWithoutValidation("Authorization", authHeader);
            }

            var jfKey = Environment.GetEnvironmentVariable("JELLYFIN_API_KEY");
            if (string.IsNullOrWhiteSpace(authHeader) && !string.IsNullOrWhiteSpace(jfKey))
            {
                req.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{jfKey}\"");
            }

            var http = _httpClientFactory.CreateClient();
            using var resp = await http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new List<SeerrScoringEngine.CandidateInfo>();
            }

            var json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return MapStreamHubSourcesToCandidates(json, query, mediaType);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "StreamHub availability query failed for {Query}", query);
            return new List<SeerrScoringEngine.CandidateInfo>();
        }
    }

    internal static List<SeerrScoringEngine.CandidateInfo> MapStreamHubSourcesToCandidates(
        string json,
        string fallbackQuery,
        string mediaType)
    {
        var result = new List<SeerrScoringEngine.CandidateInfo>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("sources", out var sources) || sources.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var el in sources.EnumerateArray())
        {
            var available = el.TryGetProperty("available", out var av) && av.ValueKind == JsonValueKind.True;
            if (!available)
            {
                continue;
            }

            var kind = el.TryGetProperty("kind", out var ke) ? (ke.GetString() ?? string.Empty) : string.Empty;
            var source = el.TryGetProperty("source", out var se) ? (se.GetString() ?? "streamhub") : "streamhub";
            if (string.Equals(kind, "library", StringComparison.OrdinalIgnoreCase) &&
                source.StartsWith("emby:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var title = el.TryGetProperty("title", out var te) ? (te.GetString() ?? fallbackQuery) : fallbackQuery;
            var height = 0;
            if (el.TryGetProperty("qualities", out var qe) && qe.ValueKind == JsonValueKind.Array)
            {
                foreach (var q in qe.EnumerateArray())
                {
                    var raw = (q.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                    var parsed = raw switch
                    {
                        "2160p" or "4k" => 2160,
                        "1080p" => 1080,
                        "720p" => 720,
                        "480p" => 480,
                        _ => int.TryParse(raw.TrimEnd('p'), out var h) ? h : 0
                    };
                    if (parsed > height) height = parsed;
                }
            }
            if (height <= 0) height = 1080;

            var langs = new List<string>();
            if (el.TryGetProperty("audioLanguages", out var ae) && ae.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in ae.EnumerateArray())
                {
                    var lv = a.GetString();
                    if (!string.IsNullOrWhiteSpace(lv)) langs.Add(lv);
                }
            }
            if (langs.Count == 0) langs.Add("jpn");

            var epCount = el.TryGetProperty("episodeCount", out var ee) && ee.TryGetInt32(out var ev) ? ev : (mediaType == "movie" ? 1 : 12);
            var isRealFile = string.Equals(kind, "indexer", StringComparison.OrdinalIgnoreCase);
            var priority = isRealFile ? 30 : (source.StartsWith("direct:", StringComparison.OrdinalIgnoreCase) ? 20 : 18);

            result.Add(new SeerrScoringEngine.CandidateInfo(
                ProviderName: source,
                ProviderPriority: priority,
                IsRealFile: isRealFile,
                QualityHeight: height,
                Languages: langs.ToArray(),
                IsFullSeries: mediaType == "movie" || epCount >= 12,
                IsFullSeason: epCount >= 10 || mediaType == "movie",
                EpisodeCount: epCount,
                ExpectedEpisodeCount: mediaType == "movie" ? 1 : 12,
                Title: title,
                PayloadUrl: el.TryGetProperty("url", out var ue) ? ue.GetString() : null,
                MediaType: mediaType));
        }

        return result;
    }
}
