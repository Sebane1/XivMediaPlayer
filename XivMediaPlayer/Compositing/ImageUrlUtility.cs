using System;
using System.Globalization;

namespace XivMediaPlayer.Compositing
{
    internal static class ImageUrlUtility
    {
        // Discord attachment links carry an 'ex' query parameter holding the link
        // expiry as a hexadecimal Unix timestamp. Once it has passed, the CDN
        // answers 404/403 for that URL forever, so the link can be recognised as
        // dead without touching the network.
        private const long MinPlausibleUnixSeconds = 946_684_800;   // 2000-01-01
        private const long MaxPlausibleUnixSeconds = 4_102_444_800; // 2100-01-01

        public static string? Normalize(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            return url.Trim();
        }

        public static bool IsHttpUrl(string? url)
        {
            if (Normalize(url) is not string normalized) return false;

            return Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        public static bool IsExpiredDiscordAttachment(string? url, DateTimeOffset nowUtc)
        {
            if (Normalize(url) is not string normalized) return false;
            if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)) return false;
            if (!IsDiscordCdnHost(uri.Host)) return false;

            string? ex = GetQueryParameter(uri, "ex");
            if (string.IsNullOrWhiteSpace(ex)) return false;
            if (!TryParseUnixSeconds(ex, out long expiresUnixSeconds)) return false;

            return DateTimeOffset.FromUnixTimeSeconds(expiresUnixSeconds) <= nowUtc;
        }

        private static bool IsDiscordCdnHost(string host)
        {
            return host.Equals("media.discordapp.net", StringComparison.OrdinalIgnoreCase)
                || host.Equals("cdn.discordapp.com", StringComparison.OrdinalIgnoreCase);
        }

        private static string? GetQueryParameter(Uri uri, string name)
        {
            string query = uri.Query;
            if (string.IsNullOrEmpty(query)) return null;

            foreach (string part in query.TrimStart('?').Split('&'))
            {
                int separator = part.IndexOf('=');
                string key = separator >= 0 ? part[..separator] : part;
                if (!key.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                return separator >= 0 ? Uri.UnescapeDataString(part[(separator + 1)..]) : string.Empty;
            }

            return null;
        }

        private static bool TryParseUnixSeconds(string value, out long seconds)
        {
            // Discord encodes 'ex' as a hexadecimal Unix timestamp.
            if (!long.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out seconds))
            {
                return false;
            }

            // Reject implausible values so garbage never counts as a real expiry.
            return seconds >= MinPlausibleUnixSeconds && seconds <= MaxPlausibleUnixSeconds;
        }
    }
}
