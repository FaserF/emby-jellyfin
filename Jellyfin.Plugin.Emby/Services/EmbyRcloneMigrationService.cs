using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Emby.Api;
using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Emby.Services;

public class EmbyRcloneMigrationService
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".ts", ".webm" };

    private static readonly Regex QualityGuardRegex = new(@"\b(2160p|4k|uhd|remux|truehd|dts-hd|atmos|flac)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly EmbyMultiServerCoordinator _coordinator;
    private readonly ILogger<EmbyRcloneMigrationService> _logger;
    private static readonly ConcurrentDictionary<string, EmbyMigrationReport> _plans = new(StringComparer.OrdinalIgnoreCase);

    public EmbyRcloneMigrationService(
        IHttpClientFactory httpClientFactory,
        ILoggerFactory loggerFactory,
        EmbyMultiServerCoordinator coordinator,
        ILogger<EmbyRcloneMigrationService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
        _coordinator = coordinator;
        _logger = logger;
    }

    public EmbyMigrationReport? GetReport(string planId)
        => !string.IsNullOrWhiteSpace(planId) && _plans.TryGetValue(planId, out var r) ? r : null;

    public async Task<EmbyMigrationReport> RunDryRunAsync(
        EmbyMigrationDryRunRequest request,
        CancellationToken cancellationToken = default)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var sourceRoot = string.IsNullOrWhiteSpace(request.SourceRoot) ? "/data/cloud_pool" : request.SourceRoot.TrimEnd('/', '\\');
        var targetRoot = string.IsNullOrWhiteSpace(config.StrmLibraryPath) ? "/data/emby" : config.StrmLibraryPath.Trim();

        var report = new EmbyMigrationReport
        {
            PlanId = Guid.NewGuid().ToString("N")[..12],
            CreatedUtc = DateTime.UtcNow,
            DryRun = true,
            SourceRoot = sourceRoot,
            TargetRoot = targetRoot
        };

        if (!Directory.Exists(sourceRoot))
        {
            report.Errors.Add($"SourceRoot '{sourceRoot}' does not exist.");
            _plans[report.PlanId] = report;
            return report;
        }

        var profiles = _coordinator.GetOrderedProfiles();
        if (profiles.Count == 0)
        {
            report.Errors.Add("No enabled Emby server profiles configured.");
            _plans[report.PlanId] = report;
            return report;
        }

        using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());
        var primary = profiles[0];
        var embyMovies = request.IncludeMovies
            ? await client.GetItemsForProfileAsync(primary, "Movie", cancellationToken: cancellationToken).ConfigureAwait(false)
            : new List<EmbyItemDto>();

        var files = Directory.EnumerateFiles(sourceRoot, "*.*", SearchOption.AllDirectories)
            .Where(f => VideoExtensions.Contains(Path.GetExtension(f)));

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileNameWithoutExtension(file);
            var match = embyMovies.FirstOrDefault(m => name.Contains(m.Name, StringComparison.OrdinalIgnoreCase));
            if (match == null) continue;

            var isHighQualityLocal = QualityGuardRegex.IsMatch(name);
            var targetStrm = Path.ChangeExtension(file, ".strm");
            report.Items.Add(new EmbyMigrationItem
            {
                Key = $"{primary.Id}:{match.Id}",
                Title = match.Name,
                MediaType = match.Type,
                SourcePath = file,
                SourceSizeBytes = new FileInfo(file).Length,
                ServerProfileId = primary.Id,
                EmbyItemId = match.Id,
                TargetStrmPath = targetStrm,
                WarnBetterQuality = isHighQualityLocal,
                QualityNote = isHighQualityLocal ? "Local file appears to be 4K/Remux/Lossless audio" : "Safe to replace with .strm",
                Status = isHighQualityLocal ? "WarnSkipped" : "Planned"
            });
        }

        _plans[report.PlanId] = report;
        return report;
    }

    public async Task<EmbyMigrationReport> ExecuteAsync(
        EmbyMigrationExecuteRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!request.ConfirmDelete)
        {
            return new EmbyMigrationReport { PlanId = request.PlanId, DryRun = false, Errors = { "confirmDelete=true is required to delete source files." } };
        }

        if (!_plans.TryGetValue(request.PlanId, out var plan))
        {
            return new EmbyMigrationReport { PlanId = request.PlanId, DryRun = false, Errors = { "Migration plan not found." } };
        }

        plan.DryRun = false;
        var overrides = new HashSet<string>(request.OverrideKeys ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        using var client = new EmbyApiClient(_httpClientFactory.CreateClient("Emby"), _loggerFactory.CreateLogger<EmbyApiClient>());
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        foreach (var item in plan.Items)
        {
            if (item.WarnBetterQuality && !overrides.Contains(item.Key))
            {
                item.Status = "Skipped (WarnBetterQuality)";
                continue;
            }

            var profile = _coordinator.ResolveProfile(item.ServerProfileId);
            if (profile == null)
            {
                item.Status = "Failed (Profile missing)";
                continue;
            }

            var (baseUrl, token, _, _) = await client.EnsureAuthenticatedAsync(profile, null, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
            {
                item.Status = "Failed (Auth failed)";
                continue;
            }

            try
            {
                var streamUrl = config.UseDirectEmbyStreamUrls
                    ? client.GetDirectStreamUrl(baseUrl, item.EmbyItemId, token)
                    : $"{config.GetPublicServerUrl()}/api/embyPlugin/stream/{item.EmbyItemId}/stream.mkv";

                await File.WriteAllTextAsync(item.TargetStrmPath, streamUrl, cancellationToken).ConfigureAwait(false);
                if (File.Exists(item.SourcePath))
                {
                    File.Delete(item.SourcePath);
                }

                item.Status = "Migrated";
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Migration failed for {SourcePath}", item.SourcePath);
                item.Status = $"Failed ({ex.Message})";
            }
        }

        return plan;
    }
}
