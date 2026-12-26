using System.Collections.Concurrent;
using System.Reflection;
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
        bool BypassCache = false);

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
        => EvaluateCoreAsync(request.Query, request.Category, request.Providers, request.BypassCache, cancellationToken);

    [HttpGet("arr/upgrade")]
    [HttpPost("arr/upgrade")]
    [AllowAnonymous]
    public Task<ActionResult> ArrUpgradeAsync(
        [FromQuery] string query,
        [FromQuery] string category = "Series",
        [FromQuery] string providers = "Auto",
        [FromQuery] string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var providedKey = apiKey ?? Request.Headers["X-Api-Key"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(cfg.ArrApiKey) &&
            !string.Equals(cfg.ArrApiKey.Trim(), providedKey?.Trim(), StringComparison.Ordinal))
        {
            return Task.FromResult<ActionResult>(Unauthorized(new { error = "Invalid Arr API key" }));
        }

        return EvaluateCoreAsync(query, category, providers, bypassCache: false, cancellationToken);
    }

    private async Task<ActionResult> EvaluateCoreAsync(
        string query,
        string category,
        string providersArg,
        bool bypassCache,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return BadRequest(new { error = "query is required" });
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var auto = config.AutoMode ?? new AutoModeSettings();
        var profile = SeerrScoringEngine.ResolveProfile(config, category);
        var cacheKey = $"{category}|{providersArg}|{query.Trim().ToLowerInvariant()}|{profile.Id}";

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
                        var langs = streamLangs.Length > 0 ? streamLangs : new[] { "en" };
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
}
