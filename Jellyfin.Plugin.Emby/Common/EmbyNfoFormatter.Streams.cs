using System.Net;
using System.Text;
using Jellyfin.Plugin.Emby.Models;

namespace Jellyfin.Plugin.Emby.Common;

public static partial class EmbyNfoFormatter
{
    internal static bool IsExpiringSignedArtworkUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        return url.Contains("?exp=", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("&exp=", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("&sig=", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("?sig=", StringComparison.OrdinalIgnoreCase);
    }

    public static void AppendFileInfoXml(StringBuilder sb, EmbyItemDto item)
    {
        var ms = item.MediaSources?.FirstOrDefault();
        var ticks = ms?.RunTimeTicks ?? item.RunTimeTicks ?? 0;
        var durSec = ticks > 0 ? ticks / 10_000_000 : 0;

        if (ms?.MediaStreams != null && ms.MediaStreams.Count > 0)
        {
            sb.AppendLine("  <fileinfo>");
            sb.AppendLine("    <streamdetails>");
            foreach (var st in ms.MediaStreams)
            {
                if (string.Equals(st.Type, "Video", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("      <video>");
                    if (!string.IsNullOrWhiteSpace(st.Codec))
                    {
                        sb.AppendLine($"        <codec>{WebUtility.HtmlEncode(st.Codec)}</codec>");
                    }

                    if (st.Width.HasValue && st.Height.HasValue)
                    {
                        sb.AppendLine($"        <width>{st.Width.Value}</width>");
                        sb.AppendLine($"        <height>{st.Height.Value}</height>");
                    }

                    if (!string.IsNullOrWhiteSpace(st.AspectRatio))
                    {
                        sb.AppendLine($"        <aspect>{WebUtility.HtmlEncode(st.AspectRatio)}</aspect>");
                    }

                    if (st.BitRate.HasValue)
                    {
                        sb.AppendLine($"        <bitrate>{st.BitRate.Value}</bitrate>");
                    }

                    if (st.BitDepth.HasValue)
                    {
                        sb.AppendLine($"        <bitdepth>{st.BitDepth.Value}</bitdepth>");
                    }

                    if (!string.IsNullOrWhiteSpace(st.VideoRange))
                    {
                        sb.AppendLine($"        <hdrtype>{WebUtility.HtmlEncode(st.VideoRange)}</hdrtype>");
                    }

                    sb.AppendLine($"        <scantype>{(st.IsInterlaced ? "interlaced" : "progressive")}</scantype>");

                    if (durSec > 0)
                    {
                        sb.AppendLine($"        <durationinseconds>{durSec}</durationinseconds>");
                    }

                    sb.AppendLine("      </video>");
                }
                else if (string.Equals(st.Type, "Audio", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("      <audio>");
                    if (!string.IsNullOrWhiteSpace(st.Codec))
                    {
                        sb.AppendLine($"        <codec>{WebUtility.HtmlEncode(st.Codec)}</codec>");
                    }

                    if (!string.IsNullOrWhiteSpace(st.Language))
                    {
                        sb.AppendLine($"        <language>{WebUtility.HtmlEncode(st.Language)}</language>");
                    }

                    if (!string.IsNullOrWhiteSpace(st.DisplayTitle ?? st.Title))
                    {
                        sb.AppendLine($"        <title>{WebUtility.HtmlEncode(st.DisplayTitle ?? st.Title)}</title>");
                    }

                    sb.AppendLine($"        <channels>{st.Channels ?? 2}</channels>");
                    if (st.BitRate.HasValue)
                    {
                        sb.AppendLine($"        <bitrate>{st.BitRate.Value}</bitrate>");
                    }

                    if (st.SampleRate.HasValue)
                    {
                        sb.AppendLine($"        <samplingrate>{st.SampleRate.Value}</samplingrate>");
                    }

                    sb.AppendLine("      </audio>");
                }
                else if (string.Equals(st.Type, "Subtitle", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine("      <subtitle>");
                    if (!string.IsNullOrWhiteSpace(st.Language))
                    {
                        sb.AppendLine($"        <language>{WebUtility.HtmlEncode(st.Language)}</language>");
                    }

                    if (!string.IsNullOrWhiteSpace(st.Codec))
                    {
                        sb.AppendLine($"        <format>{WebUtility.HtmlEncode(st.Codec)}</format>");
                    }

                    if (!string.IsNullOrWhiteSpace(st.DisplayTitle ?? st.Title))
                    {
                        sb.AppendLine($"        <title>{WebUtility.HtmlEncode(st.DisplayTitle ?? st.Title)}</title>");
                    }

                    if (st.IsForced)
                    {
                        sb.AppendLine("        <forced>true</forced>");
                    }
                    if (st.IsDefault)
                    {
                        sb.AppendLine("        <default>true</default>");
                    }

                    sb.AppendLine("      </subtitle>");
                }
            }

            sb.AppendLine("    </streamdetails>");
            sb.AppendLine("  </fileinfo>");
        }

        var dedupChapters = DeduplicateChapters(item.Chapters);
        if (dedupChapters.Count > 0)
        {
            sb.AppendLine("  <chapters>");
            foreach (var ch in dedupChapters)
            {
                sb.AppendLine("    <chapter>");
                if (!string.IsNullOrWhiteSpace(ch.Name))
                {
                    sb.AppendLine($"      <name>{WebUtility.HtmlEncode(ch.Name.Trim())}</name>");
                }
                sb.AppendLine($"      <startpositionticks>{ch.StartPositionTicks}</startpositionticks>");
                sb.AppendLine("    </chapter>");
            }
            sb.AppendLine("  </chapters>");
        }
    }

    public static List<EmbyChapterDto> DeduplicateChapters(IReadOnlyList<EmbyChapterDto>? chapters)
    {
        var result = new List<EmbyChapterDto>();
        if (chapters == null || chapters.Count == 0)
        {
            return result;
        }

        var seen = new HashSet<(long Ticks, string Name)>();
        foreach (var ch in chapters)
        {
            var name = ch.Name?.Trim() ?? string.Empty;
            if (seen.Add((ch.StartPositionTicks, name)))
            {
                result.Add(ch);
            }
        }

        return result;
    }
}
