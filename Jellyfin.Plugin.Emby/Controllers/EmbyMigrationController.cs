using Jellyfin.Plugin.Emby.Common;
using Jellyfin.Plugin.Emby.Models;
using Jellyfin.Plugin.Emby.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Emby.Controllers;

[ApiController]
[Authorize]
[Route("api/embyPlugin/Migration")]
public class EmbyMigrationController : ControllerBase
{
    private readonly EmbyRcloneMigrationService _migrationService;
    private readonly IUserManager? _userManager;

    public EmbyMigrationController(
        EmbyRcloneMigrationService migrationService,
        IUserManager? userManager = null)
    {
        _migrationService = migrationService;
        _userManager = userManager;
    }

    private bool IsAdmin()
        => ControllerAuthHelper.TryGetCaller(User, _userManager, out var caller) && caller != null && caller.IsAdmin;

    [HttpPost("DryRun")]
    public async Task<ActionResult<EmbyMigrationReport>> DryRun(
        [FromBody] EmbyMigrationDryRunRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsAdmin()) return Forbid();
        var report = await _migrationService.RunDryRunAsync(request, cancellationToken).ConfigureAwait(false);
        return Ok(report);
    }

    [HttpGet("Report/{planId}")]
    public ActionResult<EmbyMigrationReport> GetReport(string planId)
    {
        if (!IsAdmin()) return Forbid();
        var report = _migrationService.GetReport(planId);
        return report != null ? Ok(report) : NotFound();
    }

    [HttpPost("Execute")]
    public async Task<ActionResult<EmbyMigrationReport>> Execute(
        [FromBody] EmbyMigrationExecuteRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!IsAdmin()) return Forbid();
        var report = await _migrationService.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
        return Ok(report);
    }
}
