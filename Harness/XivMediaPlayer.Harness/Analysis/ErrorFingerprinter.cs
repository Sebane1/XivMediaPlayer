using System.Text;
using System.Text.RegularExpressions;

namespace XivMediaPlayer.Harness.Analysis;

public sealed class FingerprintHit
{
    public string Key { get; init; } = string.Empty;
    public string Category { get; init; } = "other";
    public string RawLine { get; init; } = string.Empty;
    public string NormalizedLine { get; init; } = string.Empty;
}

/// <summary>
/// Normalizes log entries into stable fingerprints so the same underlying error
/// (across users, versions, timestamps, URLs, paths) aggregates into one bucket.
/// </summary>
public static class ErrorFingerprinter
{
    private static readonly Regex TimestampPrefix = new(
        @"^\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}(?:[.,]\d+)?\s*(?:[+-]\d{2}:?\d{2}|Z)?\s*",
        RegexOptions.Compiled);

    private static readonly Regex BracketTags = new(
        @"\[(?:XivMediaPlayer|Media Player|WRN|ERR|INF|DBG|TRC|VLC-[A-Z]+|HITCH)\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PipeLevels = new(
        @"\|\s*(?:WRN|ERR|INF|DBG|TRC)\s*\|",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex GuidRegex = new(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.Compiled);

    private static readonly Regex HexRegex = new(@"\b0x[0-9a-fA-F]+\b", RegexOptions.Compiled);

    private static readonly Regex UrlRegex = new(
        @"(https?|rtsp|rtmp|mms)://[^\s''\\""<>]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex WindowsPathRegex = new(
        @"\b[A-Za-z]:\\[^\s''\\""<>|]*",
        RegexOptions.Compiled);

    private static readonly Regex NumberRegex = new(@"\b\d+\b", RegexOptions.Compiled);

    private static readonly Regex AnsiEscapeRegex = new(@"\x1b\[[0-9;]*[A-Za-z]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)", RegexOptions.Compiled);

    private static readonly (string Category, string[] Patterns)[] CategoryRules =
    {
        ("ytdlp", new[] { "yt-dlp", "ytdlp", "youtube", "sabr", "stream url", "format requested", "helper" }),
        ("network", new[] { "gnutls", "tls", "ssl", "certificate", "peer error", "connection", "timeout", "dns", "socket", "http: peer", "failed to connect", "network" }),
        ("playback", new[] { "vlc", "demux", "decoder", "codec", "avcodec", "hls", "m3u8", "play()", "playback", "media error", "es_out", "buffer" }),
        ("audio", new[] { "audio", "wasapi", "naudio", "volume", "pan ", "pcm", "sample" }),
        ("rendering", new[] { "texture", "shader", "d3d", "direct3d", "render", "uibuilder", "imgui", "overlay", "draw", "gpu", "vortice" }),
        ("browser", new[] { "cef", "browser", "cookie", "chromium" }),
        ("exception", new[] { "nullreference", "indexoutofrange", "invalidoperation", "keynotfound", "notfoundexception", "filenotfound", "stack trace", "   at " }),
        ("crash", new[] { "access violation", "segfault", "fatal", "crash", "out of memory", "oom" }),
    };

    public static string Categorize(string entry)
    {
        string lower = entry.ToLowerInvariant();
        foreach ((string category, string[] patterns) in CategoryRules)
        {
            foreach (string pattern in patterns)
            {
                if (lower.Contains(pattern, StringComparison.Ordinal))
                {
                    return category;
                }
            }
        }

        return "other";
    }

    public static bool IsErrorLike(string entry)
    {
        if (string.IsNullOrWhiteSpace(entry))
        {
            return false;
        }

        return entry.Contains("[WRN]", StringComparison.OrdinalIgnoreCase)
            || entry.Contains("[ERR]", StringComparison.OrdinalIgnoreCase)
            || entry.Contains("| WRN |", StringComparison.OrdinalIgnoreCase)
            || entry.Contains("| ERR |", StringComparison.OrdinalIgnoreCase)
            || entry.Contains("Exception", StringComparison.OrdinalIgnoreCase)
            || entry.Contains("error", StringComparison.OrdinalIgnoreCase)
            || entry.Contains("failed", StringComparison.OrdinalIgnoreCase)
            || entry.Contains("fatal", StringComparison.OrdinalIgnoreCase);
    }

    public static string Normalize(string entry)
    {
        // Use the first line as the fingerprint basis; stack traces add noise.
        string firstLine = entry.Split('\n')[0];
        string text = firstLine.Trim();

        // Strip ANSI escape sequences (terminal colors from embedded tool output);
        // they are noise and make keys impossible to copy verbatim.
        text = AnsiEscapeRegex.Replace(text, string.Empty);
        text = TimestampPrefix.Replace(text, string.Empty);
        text = PipeLevels.Replace(text, " ");
        text = BracketTags.Replace(text, " ");
        text = GuidRegex.Replace(text, "<guid>");
        text = HexRegex.Replace(text, "<hex>");
        text = UrlRegex.Replace(text, match =>
        {
            string url = match.Value;
            int schemeEnd = url.IndexOf("://", StringComparison.Ordinal) + 3;
            int hostEnd = url.IndexOfAny(new[] { '/', '?', '#' }, schemeEnd);
            string host = hostEnd < 0 ? url[schemeEnd..] : url[schemeEnd..hostEnd];
            return "<url:" + host.ToLowerInvariant() + ">";
        });
        text = WindowsPathRegex.Replace(text, "<path>");
        text = NumberRegex.Replace(text, "<n>");
        text = Regex.Replace(text, @"\s+", " ").Trim();

        if (text.Length > 240)
        {
            text = text[..240];
        }

        return text;
    }

    public static FingerprintHit? HitFromEntry(string entry)
    {
        if (!IsErrorLike(entry))
        {
            return null;
        }

        string normalized = Normalize(entry);
        if (normalized.Length == 0)
        {
            return null;
        }

        return new FingerprintHit
        {
            Key = normalized,
            Category = Categorize(entry),
            RawLine = entry.Length > 600 ? entry[..600] + "..." : entry,
            NormalizedLine = normalized,
        };
    }

    public static string ShortOwner(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return "unknown";
        }

        return ownerId.Length <= 8 ? ownerId : ownerId[..8];
    }
}
