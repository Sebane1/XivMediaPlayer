using System.Text.RegularExpressions;

namespace XivMediaPlayer.Harness.Analysis;

/// <summary>
/// Scrubs plausible secrets/PII from log samples before they are written to
/// artifacts or sent to an LLM agent.
/// </summary>
public static class SecretRedactor
{
    private static readonly Regex CookieRegex = new(
        @"(?i)\bcookie\s*[:=]\s*[^\s,;""']+",
        RegexOptions.Compiled);

    private static readonly Regex TokenRegex = new(
        @"(?i)\b(access[_-]?token|refresh[_-]?token|api[_-]?key|secret|password|passwd|pwd)\s*[:=]\s*[^\s,;""']+",
        RegexOptions.Compiled);

    private static readonly Regex BearerRegex = new(
        @"(?i)\bbearer\s+[A-Za-z0-9\-._~+/]+=*",
        RegexOptions.Compiled);

    private static readonly Regex AuthHeaderRegex = new(
        @"(?i)\bauthorization\s*[:=]\s*[^\s,;""']+",
        RegexOptions.Compiled);

    // Stream-proxy session ids and encoded target URLs in proxy MRLs
    // (the target decodes to the user's watched URL — treat as PII).
    private static readonly Regex ProxySidRegex = new(
        @"(?i)\bsid=[A-Za-z0-9]+",
        RegexOptions.Compiled);

    private static readonly Regex TargetParamRegex = new(
        @"(?i)\btarget=[A-Za-z0-9%+=_\-.]+",
        RegexOptions.Compiled);

    private static readonly Regex AnsiEscapeRegex = new(
        @"\x1b\[[0-9;]*[A-Za-z]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)",
        RegexOptions.Compiled);

    private static readonly Regex LongBlobRegex = new(
        @"\b[A-Za-z0-9+/]{120,}={0,2}\b",
        RegexOptions.Compiled);

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string result = text;
        result = AnsiEscapeRegex.Replace(result, string.Empty);
        result = CookieRegex.Replace(result, "cookie=[redacted]");
        result = TokenRegex.Replace(result, "$1=[redacted]");
        result = BearerRegex.Replace(result, "Bearer [redacted]");
        result = AuthHeaderRegex.Replace(result, "authorization=[redacted]");
        result = ProxySidRegex.Replace(result, "sid=[redacted]");
        result = TargetParamRegex.Replace(result, "target=[redacted]");
        result = LongBlobRegex.Replace(result, "[redacted-blob]");
        return result;
    }
}
