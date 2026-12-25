using System.Text;
using System.Text.Json;

namespace XivMediaPlayer.Harness.Analysis;

public sealed class FingerprintAggregate
{
    public string Key { get; init; } = string.Empty;
    public int Count { get; set; }
    public int ReportCount { get; set; }
    public string Category { get; set; } = "other";
    public List<string> Samples { get; } = new();
    public List<string> PluginVersions { get; } = new();
    public HashSet<string> Owners { get; } = new(StringComparer.Ordinal);
    public DateTime? FirstSeenUtc { get; set; }
    public DateTime? LastSeenUtc { get; set; }

    internal HashSet<string> CountedReports { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ErrorDigest
{
    public DateTime GeneratedUtc { get; init; }
    public int WindowDays { get; init; }
    public int ReportCount { get; init; }
    public int EntryCount { get; init; }
    public int TotalErrorHits { get; init; }
    public List<FingerprintAggregate> Fingerprints { get; init; } = new();

    public static ErrorDigest Build(IReadOnlyList<DiagnosticReport> reports, int topN, int windowDays)
    {
        var aggregates = new Dictionary<string, FingerprintAggregate>(StringComparer.Ordinal);
        int entryCount = 0;
        int totalHits = 0;

        foreach (DiagnosticReport report in reports)
        {
            foreach (string entry in report.Entries)
            {
                entryCount++;
                FingerprintHit? hit = ErrorFingerprinter.HitFromEntry(entry);
                if (hit == null)
                {
                    continue;
                }

                totalHits++;
                if (!aggregates.TryGetValue(hit.Key, out FingerprintAggregate? agg))
                {
                    agg = new FingerprintAggregate { Key = hit.Key, Category = hit.Category };
                    aggregates[hit.Key] = agg;
                }

                agg.Count++;
                if (agg.CountedReports.Add(report.FilePath))
                {
                    agg.ReportCount = agg.CountedReports.Count;
                }

                if (agg.Samples.Count < 3)
                {
                    string sample = SecretRedactor.Redact(hit.RawLine);
                    if (!agg.Samples.Contains(sample, StringComparer.Ordinal))
                    {
                        agg.Samples.Add(sample);
                    }
                }

                if (!string.IsNullOrEmpty(report.PluginVersion) && !agg.PluginVersions.Contains(report.PluginVersion))
                {
                    agg.PluginVersions.Add(report.PluginVersion);
                }

                if (!string.IsNullOrEmpty(report.OwnerId))
                {
                    agg.Owners.Add(ErrorFingerprinter.ShortOwner(report.OwnerId));
                }

                DateTime seen = report.ReportDateUtc;
                if (agg.FirstSeenUtc == null || seen < agg.FirstSeenUtc)
                {
                    agg.FirstSeenUtc = seen;
                }

                if (agg.LastSeenUtc == null || seen > agg.LastSeenUtc)
                {
                    agg.LastSeenUtc = seen;
                }
            }
        }

        List<FingerprintAggregate> sorted = aggregates.Values
            .OrderByDescending(a => a.Count)
            .ThenBy(a => a.Key, StringComparer.Ordinal)
            .ToList();

        return new ErrorDigest
        {
            GeneratedUtc = DateTime.UtcNow,
            WindowDays = windowDays,
            ReportCount = reports.Count,
            EntryCount = entryCount,
            TotalErrorHits = totalHits,
            Fingerprints = topN > 0 ? sorted.Take(topN).ToList() : sorted,
        };
    }

    public string ToMarkdown(int maxSamplesPerEntry = 3)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# XivMediaPlayer Diagnostic Digest");
        sb.AppendLine();
        sb.AppendLine($"- Generated (UTC): {GeneratedUtc:O}");
        sb.AppendLine($"- Window: {(WindowDays > 0 ? $"last {WindowDays} day(s)" : "all time")}");
        sb.AppendLine($"- Reports analyzed: {ReportCount}");
        sb.AppendLine($"- Log entries scanned: {EntryCount:N0}");
        sb.AppendLine($"- Error-like entries: {TotalErrorHits:N0}");
        sb.AppendLine($"- Distinct fingerprints shown: {Fingerprints.Count}");
        sb.AppendLine();
        sb.AppendLine("## Most common errors");
        sb.AppendLine();
        sb.AppendLine("| # | Count | Reports | Category | Versions | Fingerprint |");
        sb.AppendLine("|---|-------|---------|----------|----------|-------------|");
        int i = 1;
        foreach (FingerprintAggregate agg in Fingerprints)
        {
            string versions = agg.PluginVersions.Count > 0 ? string.Join(", ", agg.PluginVersions.Take(4)) : "-";
            string key = agg.Key.Length > 110 ? agg.Key[..110] + "..." : agg.Key;
            sb.AppendLine($"| {i} | {agg.Count} | {agg.ReportCount} | {agg.Category} | {versions} | `{EscapePipe(key)}` |");
            i++;
        }

        sb.AppendLine();
        sb.AppendLine("## Fingerprint details");
        sb.AppendLine();
        i = 1;
        foreach (FingerprintAggregate agg in Fingerprints)
        {
            sb.AppendLine($"### {i}. `{EscapeCode(agg.Key)}`");
            sb.AppendLine();
            sb.AppendLine($"- Category: {agg.Category}");
            sb.AppendLine($"- Occurrences: {agg.Count} across {agg.ReportCount} report(s)");
            sb.AppendLine($"- Plugin versions: {(agg.PluginVersions.Count > 0 ? string.Join(", ", agg.PluginVersions) : "unknown")}");
            sb.AppendLine($"- Distinct owners: {agg.Owners.Count}");
            sb.AppendLine($"- First seen (UTC): {agg.FirstSeenUtc:O}");
            sb.AppendLine($"- Last seen (UTC): {agg.LastSeenUtc:O}");
            if (agg.Samples.Count > 0)
            {
                sb.AppendLine("- Samples:");
                sb.AppendLine();
                foreach (string sample in agg.Samples.Take(maxSamplesPerEntry))
                {
                    sb.AppendLine("> " + sample.Replace("\n", "\n> "));
                }
            }

            sb.AppendLine();
            i++;
        }

        return sb.ToString();
    }

    public string ToJson()
    {
        var payload = new
        {
            generatedUtc = GeneratedUtc,
            windowDays = WindowDays,
            reportCount = ReportCount,
            entryCount = EntryCount,
            totalErrorHits = TotalErrorHits,
            fingerprints = Fingerprints.Select((a, idx) => new
            {
                rank = idx + 1,
                key = a.Key,
                count = a.Count,
                reportCount = a.ReportCount,
                category = a.Category,
                pluginVersions = a.PluginVersions,
                ownerCount = a.Owners.Count,
                firstSeenUtc = a.FirstSeenUtc,
                lastSeenUtc = a.LastSeenUtc,
                samples = a.Samples,
            }),
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string EscapePipe(string text) => text.Replace("|", "\\|");
    private static string EscapeCode(string text) => text.Replace("`", "'");
}
