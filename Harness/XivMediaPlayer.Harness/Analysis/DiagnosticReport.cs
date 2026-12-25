using System.Text;
using System.Text.RegularExpressions;

namespace XivMediaPlayer.Harness.Analysis;

/// <summary>
/// A parsed DiagnosticReports log file. These files are written by XivMediaPlayer.Server's
/// DiagnosticsController when plugin clients submit error reports:
///   ReportId: ...
///   ReceivedUtc: ...
///   ClientUtc: ...
///   Trigger: ...
///   PluginVersion: ...
///   OwnerId: ...
///   Summary: ...
///   [UserNote: ...]
///   ------------------------------------------------------------
///   &lt;log entries separated by blank lines&gt;
/// </summary>
public sealed class DiagnosticReport
{
    public string FilePath { get; init; } = string.Empty;
    public string ReportId { get; set; } = string.Empty;
    public DateTime? ReceivedUtc { get; set; }
    public DateTime? ClientUtc { get; set; }
    public string Trigger { get; set; } = string.Empty;
    public string PluginVersion { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string? UserNote { get; set; }
    public List<string> Entries { get; init; } = new();
    public DateTime FileWriteUtc { get; set; }
    public long FileLength { get; set; }

    /// <summary>Date used for windowing: filename timestamp when parseable, else file write time.</summary>
    public DateTime ReportDateUtc
    {
        get
        {
            string name = Path.GetFileName(FilePath);
            if (name.Length >= 15 &&
                DateTime.TryParseExact(name[..15], "yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out DateTime parsed))
            {
                return parsed;
            }

            return ReceivedUtc ?? FileWriteUtc;
        }
    }

    public static DiagnosticReport Parse(string filePath)
    {
        string text = File.ReadAllText(filePath);
        FileInfo info = new(filePath);
        DateTime fileWriteUtc = info.LastWriteTimeUtc;

        var report = new DiagnosticReport
        {
            FilePath = filePath,
            FileWriteUtc = fileWriteUtc,
            FileLength = info.Length,
        };

        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        int separatorIndex = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            if (Regex.IsMatch(lines[i], @"^-{20,}$"))
            {
                separatorIndex = i;
                break;
            }
        }

        if (separatorIndex < 0)
        {
            // Not a structured report (maybe a raw log). Treat everything as entries.
            report.Trigger = "raw";
            report.Entries.AddRange(SplitEntries(lines));
            return report;
        }

        string? userNoteBuilder = null;
        for (int i = 0; i < separatorIndex; i++)
        {
            string line = lines[i];
            if (line.Length == 0)
            {
                continue;
            }

            Match match = Regex.Match(line, @"^([A-Za-z]+):\s?(.*)$");
            if (!match.Success)
            {
                // Continuation of a multi-line UserNote.
                if (userNoteBuilder != null)
                {
                    userNoteBuilder += "\n" + line;
                }

                continue;
            }

            string key = match.Groups[1].Value;
            string value = match.Groups[2].Value;
            switch (key)
            {
                case "ReportId":
                    report.ReportId = value;
                    userNoteBuilder = null;
                    break;
                case "ReceivedUtc":
                    report.ReceivedUtc = TryParseDate(value);
                    userNoteBuilder = null;
                    break;
                case "ClientUtc":
                    report.ClientUtc = TryParseDate(value);
                    userNoteBuilder = null;
                    break;
                case "Trigger":
                    report.Trigger = value;
                    userNoteBuilder = null;
                    break;
                case "PluginVersion":
                    report.PluginVersion = value;
                    userNoteBuilder = null;
                    break;
                case "OwnerId":
                    report.OwnerId = value;
                    userNoteBuilder = null;
                    break;
                case "Summary":
                    report.Summary = value;
                    userNoteBuilder = null;
                    break;
                case "UserNote":
                    userNoteBuilder = value;
                    break;
                default:
                    userNoteBuilder = null;
                    break;
            }
        }

        report.UserNote = userNoteBuilder;

        var bodyLines = lines.Skip(separatorIndex + 1).ToList();
        report.Entries.AddRange(SplitEntries(bodyLines));
        return report;
    }

    private static IEnumerable<string> SplitEntries(IEnumerable<string> lines)
    {
        var current = new StringBuilder();
        foreach (string raw in lines)
        {
            string line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }

                continue;
            }

            if (current.Length > 0)
            {
                current.Append('\n');
            }

            current.Append(line);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    private static DateTime? TryParseDate(string value)
    {
        if (DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out DateTime parsed))
        {
            return parsed.ToUniversalTime();
        }

        return null;
    }
}
