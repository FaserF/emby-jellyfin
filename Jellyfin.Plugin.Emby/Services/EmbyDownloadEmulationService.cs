using System.Text.RegularExpressions;
using Jellyfin.Plugin.Emby.Models;

namespace Jellyfin.Plugin.Emby.Services;

public class EmbyDownloadEmulationService
{
    private static readonly Regex MetaRegex = new(@"<meta\s+type=""embyfederation"">([^<]+)</meta>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private readonly EmbyTransferService _transferService;

    public EmbyDownloadEmulationService(EmbyTransferService transferService)
    {
        _transferService = transferService;
    }

    public async Task<string?> AcceptSyntheticNzbAsync(string nzbContent, CancellationToken cancellationToken = default)
    {
        var match = MetaRegex.Match(nzbContent ?? string.Empty);
        if (!match.Success)
        {
            return null;
        }

        var token = System.Net.WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
        var parts = token.Split(':', 2);
        if (parts.Length != 2)
        {
            return null;
        }

        var job = await _transferService.EnqueueByEmbyItemAsync(
            new EnqueueTransferRequest
            {
                ServerProfileId = parts[0],
                EmbyItemId = parts[1]
            },
            cancellationToken).ConfigureAwait(false);

        return job?.JobId;
    }

    public object GetSabnzbdQueue()
    {
        var active = _transferService.GetJobs()
            .Where(j => j.Status == TransferStatus.Queued || j.Status == TransferStatus.Downloading || j.Status == TransferStatus.Paused)
            .Select(j => new
            {
                nzo_id = j.JobId,
                filename = j.Title,
                status = j.Status.ToString(),
                mb = Math.Round(j.TotalBytes / 1_048_576.0, 2),
                mbleft = Math.Round(Math.Max(0, j.TotalBytes - j.DownloadedBytes) / 1_048_576.0, 2),
                percentage = j.TotalBytes > 0 ? ((int)Math.Round(j.DownloadedBytes * 100.0 / j.TotalBytes)).ToString() : "0"
            }).ToList();

        return new { queue = new { status = "Downloading", slots = active, noofslots = active.Count } };
    }

    public object GetSabnzbdHistory()
    {
        var done = _transferService.GetJobs()
            .Where(j => j.Status == TransferStatus.Completed || j.Status == TransferStatus.Failed || j.Status == TransferStatus.Cancelled)
            .Select(j => new
            {
                nzo_id = j.JobId,
                name = j.Title,
                status = j.Status == TransferStatus.Completed ? "Completed" : "Failed",
                storage = j.TargetPath
            }).ToList();

        return new { history = new { slots = done, noofslots = done.Count } };
    }
}
