using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SingleShare.Services;

/// <summary>
/// Converts common text subtitle formats (such as SRT) into WebVTT for native HTML5 playback.
/// </summary>
public static partial class SubtitleConverter
{
    [GeneratedRegex(@"^(\d{2}:\d{2}:\d{2}),(\d{3})\s*-->\s*(\d{2}:\d{2}:\d{2}),(\d{3})(.*)$", RegexOptions.Compiled)]
    private static partial Regex SrtTimestampRegex();

    /// <summary>
    /// Converts an SRT subtitle payload into WebVTT format.
    /// </summary>
    public static string ConvertSrtToVtt(string srtContent)
    {
        if (string.IsNullOrEmpty(srtContent))
        {
            return "WEBVTT\n\n";
        }

        // Strip UTF-8 BOM if present.
        if (srtContent.Length > 0 && srtContent[0] == '\uFEFF')
        {
            srtContent = srtContent[1..];
        }

        var normalized = srtContent.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (normalized.TrimStart().StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
        {
            return normalized;
        }

        var sb = new StringBuilder(normalized.Length + 16);
        sb.AppendLine("WEBVTT");
        sb.AppendLine();

        var lines = normalized.Split('\n');
        foreach (var line in lines)
        {
            var match = SrtTimestampRegex().Match(line);
            if (match.Success)
            {
                sb.Append(match.Groups[1].Value)
                    .Append('.')
                    .Append(match.Groups[2].Value)
                    .Append(" --> ")
                    .Append(match.Groups[3].Value)
                    .Append('.')
                    .Append(match.Groups[4].Value)
                    .AppendLine(match.Groups[5].Value);
            }
            else
            {
                sb.AppendLine(line);
            }
        }

        return sb.ToString();
    }
}
