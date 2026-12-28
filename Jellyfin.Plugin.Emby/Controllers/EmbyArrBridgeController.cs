using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Emby.Configuration;
using Jellyfin.Plugin.Emby.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Emby.Controllers;

[ApiController]
[Route("api/embyPlugin")]
public class EmbyArrBridgeController : ControllerBase
{
    private readonly EmbyNewznabIndexerService _newznab;
    private readonly EmbyDownloadEmulationService _downloadService;

    public EmbyArrBridgeController(
        EmbyNewznabIndexerService newznab,
        EmbyDownloadEmulationService downloadService)
    {
        _newznab = newznab;
        _downloadService = downloadService;
    }

    private static PluginConfiguration EnsureConfig()
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        if (string.IsNullOrWhiteSpace(cfg.ArrApiKey))
        {
            cfg.ArrApiKey = Guid.NewGuid().ToString("N");
            Plugin.Instance?.SaveConfiguration();
        }

        return cfg;
    }

    private static bool IsAuthorized(string? apikey, PluginConfiguration cfg)
        => cfg.EnableArrIndexer &&
           !string.IsNullOrWhiteSpace(cfg.ArrApiKey) &&
           !string.IsNullOrWhiteSpace(apikey) &&
           CryptographicOperations.FixedTimeEquals(
               Encoding.UTF8.GetBytes(apikey.Trim()),
               Encoding.UTF8.GetBytes(cfg.ArrApiKey.Trim()));

    [HttpGet("Newznab")]
    [AllowAnonymous]
    public async Task<IActionResult> Newznab(
        [FromQuery] string? t = "caps",
        [FromQuery] string? apikey = null,
        [FromQuery] string? q = null,
        [FromQuery] string? tvdbid = null,
        [FromQuery] string? imdbid = null,
        [FromQuery] string? tmdbid = null,
        [FromQuery] int? season = null,
        [FromQuery] int? ep = null,
        [FromQuery] string? id = null,
        CancellationToken cancellationToken = default)
    {
        var cfg = EnsureConfig();
        if (!cfg.EnableArrIndexer)
        {
            return NotFound();
        }

        var mode = (t ?? "caps").ToLowerInvariant();
        if (mode == "caps")
        {
            return Content(_newznab.BuildCapsXml(), "application/xml", Encoding.UTF8);
        }

        if (!IsAuthorized(apikey, cfg))
        {
            return Unauthorized(new { error = "Invalid or missing ArrApiKey." });
        }

        if (mode == "get")
        {
            if (string.IsNullOrWhiteSpace(id)) return BadRequest();
            var nzbXml = _newznab.BuildSyntheticNzb(id);
            return File(Encoding.UTF8.GetBytes(nzbXml), "application/x-nzb", "EmbyFederation-Release.nzb");
        }

        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var rss = await _newznab.SearchRssAsync(mode, q, tmdbid, tvdbid, imdbid, season, ep, baseUrl, cfg.ArrApiKey, cancellationToken).ConfigureAwait(false);
        return Content(rss, "application/rss+xml", Encoding.UTF8);
    }

    [HttpGet("Sabnzbd/api")]
    [HttpPost("Sabnzbd/api")]
    [AllowAnonymous]
    public async Task<IActionResult> SabnzbdApi(
        [FromQuery] string? mode = null,
        [FromQuery] string? apikey = null,
        IFormFile? name = null,
        CancellationToken cancellationToken = default)
    {
        var cfg = EnsureConfig();
        if (!cfg.EnableArrIndexer)
        {
            return NotFound();
        }

        var m = (mode ?? string.Empty).ToLowerInvariant();
        if (m == "version")
        {
            return Ok(new { version = "4.2.0" });
        }

        if (!IsAuthorized(apikey, cfg))
        {
            return Unauthorized(new { status = false, error = "API Key Incorrect" });
        }

        return m switch
        {
            "auth" => Ok(new { auth = "apikey" }),
            "get_config" => Ok(new { config = new { misc = new { complete_dir = cfg.StrmLibraryPath } } }),
            "queue" => Ok(_downloadService.GetSabnzbdQueue()),
            "history" => Ok(_downloadService.GetSabnzbdHistory()),
            "addfile" when name != null => await HandleAddFileAsync(name, cancellationToken).ConfigureAwait(false),
            _ => Ok(new { status = true })
        };
    }

    private async Task<IActionResult> HandleAddFileAsync(IFormFile file, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8);
        var content = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        var jobId = await _downloadService.AcceptSyntheticNzbAsync(content, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return BadRequest(new { status = false, error = "Invalid synthetic NZB payload." });
        }

        return Ok(new { status = true, nzo_ids = new[] { jobId } });
    }
}
