using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace XivMediaPlayer.Harness.Reviewer;

/// <summary>
/// An issue as condensed by the opencode agent from the error digest.
/// </summary>
public sealed class ReviewerIssue
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Category { get; set; } = "other";
    public string Severity { get; set; } = "medium";
    public List<string> FingerprintKeys { get; set; } = new();
    public int Frequency { get; set; }
    public string Hypothesis { get; set; } = string.Empty;
    public string SuggestedFix { get; set; } = string.Empty;
    public string ReproHint { get; set; } = string.Empty;
}

public static class ReviewerIssueParser
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Extracts a JSON array of issues (or an object with an "issues" property)
    /// from free-form LLM output. Handles markdown code fences and leading/trailing prose.
    /// </summary>
    public static List<ReviewerIssue> ParseIssues(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new List<ReviewerIssue>();
        }

        string candidate = StripCodeFences(text);

        // Prefer a top-level {"issues": [...]} object; fall back to a bare [...] array.
        string? json = ExtractBalanced(candidate, '{', '}');
        if (json != null)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("issues", out JsonElement issuesElement)
                    && issuesElement.ValueKind == JsonValueKind.Array)
                {
                    return DeserializeArray(issuesElement.GetRawText());
                }

                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("issue", out JsonElement single)
                    && single.ValueKind == JsonValueKind.Object)
                {
                    var list = new List<ReviewerIssue>();
                    ReviewerIssue? one = DeserializeIssue(single);
                    if (one != null)
                    {
                        list.Add(one);
                    }

                    return list;
                }
            }
            catch (JsonException)
            {
                // Fall through to array extraction.
            }
        }

        string? arrayJson = ExtractBalanced(candidate, '[', ']');
        if (arrayJson != null)
        {
            try
            {
                return DeserializeArray(arrayJson);
            }
            catch (JsonException)
            {
                return new List<ReviewerIssue>();
            }
        }

        return new List<ReviewerIssue>();
    }

    private static List<ReviewerIssue> DeserializeArray(string arrayJson)
    {
        var issues = new List<ReviewerIssue>();
        using JsonDocument doc = JsonDocument.Parse(arrayJson);
        foreach (JsonElement element in doc.RootElement.EnumerateArray())
        {
            ReviewerIssue? issue = DeserializeIssue(element);
            if (issue != null)
            {
                issues.Add(issue);
            }
        }

        return issues;
    }

    private static ReviewerIssue? DeserializeIssue(JsonElement element)
    {
        try
        {
            ReviewerIssue? issue = element.Deserialize<ReviewerIssue>(ReadOptions);
            if (issue == null || (string.IsNullOrWhiteSpace(issue.Id) && string.IsNullOrWhiteSpace(issue.Title)))
            {
                return null;
            }

            issue.Id = NormalizeId(issue.Id, issue.Title);
            issue.Severity = NormalizeSeverity(issue.Severity);
            issue.Category = NormalizeCategory(issue.Category);
            issue.FingerprintKeys ??= new List<string>();
            return issue;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string NormalizeId(string id, string title)
    {
        string source = !string.IsNullOrWhiteSpace(id) ? id : title;
        string slug = Regex.Replace(source.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        if (slug.Length > 60)
        {
            slug = slug[..60].Trim('-');
        }

        return slug.Length > 0 ? slug : "issue";
    }

    public static string NormalizeSeverity(string severity)
    {
        string s = (severity ?? "").Trim().ToLowerInvariant();
        return s switch
        {
            "high" or "critical" or "sev1" or "p0" => "high",
            "low" or "minor" or "trivial" or "sev3" or "p2" => "low",
            _ => "medium",
        };
    }

    public static string NormalizeCategory(string category)
    {
        string c = (category ?? "").Trim().ToLowerInvariant();
        string[] allowed = { "playback", "network", "ytdlp", "rendering", "audio", "exception", "browser", "crash", "other" };
        return allowed.Contains(c) ? c : "other";
    }

    private static string StripCodeFences(string text)
    {
        // Remove ```json ... ``` fences but keep the inner content.
        string stripped = Regex.Replace(text, @"```[a-zA-Z]*\r?\n?", string.Empty);
        return stripped.Trim();
    }

    /// <summary>Finds the first balanced {...} or [...] block, respecting strings and escapes.</summary>
    private static string? ExtractBalanced(string text, char open, char close)
    {
        int start = text.IndexOf(open);
        if (start < 0)
        {
            return null;
        }

        int depth = 0;
        bool inString = false;
        bool escaped = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (c == '\\')
            {
                escaped = inString;
                continue;
            }

            if (c == '"')
            {
                inString = !inString;
                continue;
            }

            if (inString)
            {
                continue;
            }

            if (c == open)
            {
                depth++;
            }
            else if (c == close)
            {
                depth--;
                if (depth == 0)
                {
                    return text.Substring(start, i - start + 1);
                }
            }
        }

        return null;
    }
}
